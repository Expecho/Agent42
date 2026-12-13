using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>One option of a <c>choice</c> question.</summary>
public sealed record CanvasQuestionChoice(string Id, string Label);

/// <summary>One field of a <c>form</c> question. <see cref="Kind"/> is text, number, bool or select; there is no secret or file kind (ADR 0168).</summary>
public sealed record CanvasQuestionField(string Id, string Label, string Kind, IReadOnlyList<string> Options, bool Required);

/// <summary>The stored states of a question and how a widget's state is derived (expiry is lazy: nothing sweeps).</summary>
public static class CanvasQuestionStates
{
    public const string Open = "open";
    public const string Answered = "answered";
    public const string Declined = "declined";
    public const string Expired = "expired";

    /// <summary>The state of a question widget at <paramref name="now"/>: a stored answer or decline wins, else expiry, else open.</summary>
    public static string Of(CanvasWidgetRecord widget, DateTimeOffset now)
    {
        if (widget.QuestionState.Length > 0)
        {
            return widget.QuestionState;
        }

        return widget.ExpiresUtc != default && now >= widget.ExpiresUtc ? Expired : Open;
    }
}

/// <summary>
/// The parsed content of a <c>question</c> widget (ADR 0168): <c>{"prompt","type":"choice","choices":[{"id","label"}],"expiresInMinutes"}</c>
/// or <c>{"prompt","type":"form","fields":[{"id","label","kind","options","required"}]}</c>. It is what the validator checks, what the
/// owner's answer is checked against and what the page draws, so one parser decides all three. The answer it accepts is the owner's own
/// reply: it is validated against the schema and written in one canonical form (fields in schema order), so a repeat is byte-equal.
/// </summary>
public sealed partial record CanvasQuestionSpec(
    string Prompt, string Type, IReadOnlyList<CanvasQuestionChoice> Choices, IReadOnlyList<CanvasQuestionField> Fields, int ExpiresInMinutes)
{
    private const string Shape =
        "question content must be {\"prompt\":\"Deploy 1.4 to prod?\",\"type\":\"choice\",\"choices\":[{\"id\":\"yes\",\"label\":\"Yes\"},{\"id\":\"no\",\"label\":\"No\"}],\"expiresInMinutes\":60} " +
        "or {\"prompt\":\"...\",\"type\":\"form\",\"fields\":[{\"id\":\"ticket\",\"label\":\"Ticket number\",\"kind\":\"text\",\"required\":true}]} " +
        "(choice: 2 to 6 choices; form: 1 to 5 fields of kind text, number, bool or select; ids a-z, 0-9, _ or -, at most 32 characters).";

    private static readonly HashSet<string> FieldKinds = new(StringComparer.Ordinal) { "text", "number", "bool", "select" };

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex("^[a-z0-9_-]{1,32}$")]
    private static partial Regex IdPattern();

    /// <summary>Parses and bounds-checks the content; on failure <paramref name="error"/> says why. Over a bound is refused, never cut.</summary>
    public static bool TryParse(string content, out CanvasQuestionSpec? spec, out string error)
    {
        spec = null;
        error = Shape;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            return doc.RootElement.ValueKind == JsonValueKind.Object && TryRead(doc.RootElement, out spec, out error);
        }
    }

    private static bool TryRead(JsonElement root, out CanvasQuestionSpec? spec, out string error)
    {
        spec = null;
        error = Shape;
        var prompt = Str(root, "prompt");
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > CanvasLimits.MaxQuestionPromptChars)
        {
            error = $"question prompt is required, at most {CanvasLimits.MaxQuestionPromptChars} characters.";
            return false;
        }

        if (!TryExpiry(root, out var minutes, out error))
        {
            return false;
        }

        var type = Str(root, "type");
        List<CanvasQuestionChoice> choices = [];
        List<CanvasQuestionField> fields = [];
        var ok = type switch
        {
            "choice" => TryChoices(root, choices, out error),
            "form" => TryFields(root, fields, out error),
            _ => Fail("question type must be choice or form.", out error),
        };
        if (ok)
        {
            spec = new CanvasQuestionSpec(prompt, type!, choices, fields, minutes);
        }

        return ok;
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    private static string? Str(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool TryExpiry(JsonElement root, out int minutes, out string error)
    {
        minutes = CanvasLimits.DefaultQuestionExpiryMinutes;
        error = "";
        if (!root.TryGetProperty("expiresInMinutes", out var e) || e.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var value) && value is >= 1 and <= CanvasLimits.MaxQuestionExpiryMinutes)
        {
            minutes = value;
            return true;
        }

        return Fail($"question expiresInMinutes must be a whole number from 1 to {CanvasLimits.MaxQuestionExpiryMinutes}.", out error);
    }

    private static bool TryChoices(JsonElement root, List<CanvasQuestionChoice> into, out string error)
    {
        error = "";
        if (!root.TryGetProperty("choices", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is < 2 or > CanvasLimits.MaxQuestionChoices)
        {
            return Fail($"a choice question needs 2 to {CanvasLimits.MaxQuestionChoices} choices. Nothing was stored (never truncated).", out error);
        }

        foreach (var c in list.EnumerateArray())
        {
            var id = Str(c, "id");
            var label = Str(c, "label");
            if (id is null || !IdPattern().IsMatch(id) || into.Exists(x => x.Id == id))
            {
                return Fail("every choice needs a unique id of a-z, 0-9, _ or -, at most 32 characters.", out error);
            }

            if (string.IsNullOrWhiteSpace(label) || label.Length > CanvasLimits.MaxQuestionChoiceLabelChars)
            {
                return Fail($"a choice label is required, at most {CanvasLimits.MaxQuestionChoiceLabelChars} characters.", out error);
            }

            into.Add(new CanvasQuestionChoice(id, label));
        }

        return true;
    }

    private static bool TryFields(JsonElement root, List<CanvasQuestionField> into, out string error)
    {
        error = "";
        if (!root.TryGetProperty("fields", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is < 1 or > CanvasLimits.MaxQuestionFields)
        {
            return Fail($"a form question needs 1 to {CanvasLimits.MaxQuestionFields} fields. Nothing was stored (never truncated).", out error);
        }

        foreach (var f in list.EnumerateArray())
        {
            if (!TryField(f, into, out var field, out error))
            {
                return false;
            }

            into.Add(field!);
        }

        return true;
    }

    private static bool TryField(JsonElement f, List<CanvasQuestionField> existing, out CanvasQuestionField? field, out string error)
    {
        field = null;
        error = "";
        var id = Str(f, "id");
        var label = Str(f, "label");
        var kind = Str(f, "kind");
        if (id is null || !IdPattern().IsMatch(id) || existing.Exists(x => x.Id == id))
        {
            return Fail("every field needs a unique id of a-z, 0-9, _ or -, at most 32 characters.", out error);
        }

        if (string.IsNullOrWhiteSpace(label) || label.Length > CanvasLimits.MaxQuestionFieldLabelChars)
        {
            return Fail($"a field label is required, at most {CanvasLimits.MaxQuestionFieldLabelChars} characters.", out error);
        }

        if (kind is null || !FieldKinds.Contains(kind))
        {
            return Fail("a field kind must be text, number, bool or select (there is no password, secret or file field).", out error);
        }

        var required = false;
        if (f.TryGetProperty("required", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            if (r.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Fail("a field required must be true or false.", out error);
            }

            required = r.GetBoolean();
        }

        if (!TryOptions(f, kind, out var options, out error))
        {
            return false;
        }

        field = new CanvasQuestionField(id, label, kind, options, required);
        return true;
    }

    private static bool TryOptions(JsonElement f, string kind, out List<string> options, out string error)
    {
        options = [];
        error = "";
        if (kind != "select")
        {
            return true;
        }

        if (!f.TryGetProperty("options", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is < 2 or > CanvasLimits.MaxQuestionSelectOptions)
        {
            return Fail($"a select field needs 2 to {CanvasLimits.MaxQuestionSelectOptions} options.", out error);
        }

        foreach (var o in list.EnumerateArray())
        {
            var text = o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Length > CanvasLimits.MaxQuestionChoiceLabelChars || options.Contains(text))
            {
                return Fail($"a select option must be a unique, non-blank string of at most {CanvasLimits.MaxQuestionChoiceLabelChars} characters.", out error);
            }

            options.Add(text);
        }

        return true;
    }

    /// <summary>
    /// Checks the owner's <paramref name="answer"/> against the schema and writes it in canonical form: <c>{"choice":"yes"}</c> or
    /// <c>{"values":{"ticket":"A-1"}}</c> with the values in schema order. Unknown fields, a wrong type, a value outside the set and a
    /// missing required field are refused; the whole answer is capped at <see cref="CanvasLimits.MaxQuestionAnswerBytes"/>.
    /// </summary>
    public bool TryCanonicalAnswer(JsonElement answer, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        var ok = Type == "choice" ? TryChoiceAnswer(answer, out canonical, out error) : TryFormAnswer(answer, out canonical, out error);
        if (ok && Encoding.UTF8.GetByteCount(canonical) > CanvasLimits.MaxQuestionAnswerBytes)
        {
            canonical = "";
            return Fail($"the answer is larger than {CanvasLimits.MaxQuestionAnswerBytes / 1024} KB. Shorten it.", out error);
        }

        return ok;
    }

    private bool TryChoiceAnswer(JsonElement answer, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        var id = answer.ValueKind == JsonValueKind.String ? answer.GetString() : null;
        if (id is null || !Choices.Any(c => c.Id == id))
        {
            return Fail("the answer must be the id of one of the choices.", out error);
        }

        canonical = Write(w => w.WriteString("choice", id));
        return true;
    }

    private bool TryFormAnswer(JsonElement answer, out string canonical, out string error)
    {
        canonical = "";
        error = "";
        if (answer.ValueKind != JsonValueKind.Object)
        {
            return Fail("the answer must be an object of field id to value.", out error);
        }

        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in answer.EnumerateObject())
        {
            if (!Fields.Any(f => f.Id == p.Name) || !given.TryAdd(p.Name, p.Value))
            {
                return Fail($"the answer has an unknown or repeated field: {Clip(p.Name)}.", out error);
            }
        }

        if (!FormValuesOk(given, out error))
        {
            return false;
        }

        canonical = Write(w =>
        {
            w.WriteStartObject("values");
            foreach (var field in Fields.Where(f => given.ContainsKey(f.Id) && !IsBlankOptional(f, given[f.Id])))
            {
                w.WritePropertyName(field.Id);
                WriteValue(w, given[field.Id]);
            }

            w.WriteEndObject();
        });
        return true;
    }

    private bool FormValuesOk(Dictionary<string, JsonElement> given, out string error)
    {
        error = "";
        foreach (var field in Fields)
        {
            var present = given.TryGetValue(field.Id, out var value) && !IsBlankOptional(field, value);
            if (!present && field.Required)
            {
                return Fail($"the field {field.Id} is required.", out error);
            }

            if (present && !FieldValueOk(field, value, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static string Clip(string s) => s.Length <= 40 ? s : s[..40] + "...";

    // An optional text field left empty is the same as not answering it; a required one stays "present" so it is refused as blank.
    private static bool IsBlankOptional(CanvasQuestionField field, JsonElement value)
        => !field.Required && (value.ValueKind == JsonValueKind.Null
            || (field.Kind == "text" && value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString())));

    private static bool FieldValueOk(CanvasQuestionField field, JsonElement value, out string error)
    {
        error = "";
        var ok = field.Kind switch
        {
            "text" => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                && value.GetString()!.Length <= CanvasLimits.MaxQuestionAnswerTextChars,
            "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d) && value.GetRawText().Length <= 40,
            "bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => value.ValueKind == JsonValueKind.String && field.Options.Contains(value.GetString()!),
        };
        return ok || Fail($"the value of {field.Id} is not valid for a {field.Kind} field (text 1 to {CanvasLimits.MaxQuestionAnswerTextChars} characters, a finite number, true or false, or one of the options).", out error);
    }

    private static void WriteValue(Utf8JsonWriter w, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            w.WriteRawValue(value.GetRawText());
        }
        else
        {
            value.WriteTo(w);
        }
    }

    private static string Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
