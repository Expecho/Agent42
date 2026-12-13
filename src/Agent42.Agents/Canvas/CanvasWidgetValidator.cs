using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Agent42.Agents;

/// <summary>
/// Validates widget content per kind. A table of small functions, one per kind (S3776/S138 are build errors).
/// Over-cap content is refused, never truncated. Ordinary refusal is a result, not an exception.
/// </summary>
public static partial class CanvasWidgetValidator
{
    private static readonly Dictionary<CanvasWidgetKind, Func<string, CanvasValidation>> Validators = new()
    {
        [CanvasWidgetKind.Markdown] = c => ValidateText(c, CanvasLimits.MaxContentBytes, "markdown"),
        [CanvasWidgetKind.Text] = c => ValidateText(c, CanvasLimits.MaxTextBytes, "text"),
        [CanvasWidgetKind.Html] = c => ValidateText(c, CanvasLimits.MaxContentBytes, "html"),
        [CanvasWidgetKind.Diagram] = c => ValidateText(c, CanvasLimits.MaxDiagramBytes, "diagram"),
        [CanvasWidgetKind.Url] = ValidateUrlWidget,
        [CanvasWidgetKind.Status] = ValidateStatus,
        [CanvasWidgetKind.Table] = ValidateTable,
        [CanvasWidgetKind.Chart] = ValidateChart,
        [CanvasWidgetKind.Image] = ValidateImage,
        [CanvasWidgetKind.Metric] = ValidateMetric,
        [CanvasWidgetKind.Checklist] = ValidateChecklist,
        [CanvasWidgetKind.Log] = ValidateLog,
        [CanvasWidgetKind.Code] = ValidateCode,
        [CanvasWidgetKind.Map] = ValidateMap,
        [CanvasWidgetKind.Question] = ValidateQuestion,
    };

    private static readonly HashSet<string> StatusStates = new(StringComparer.Ordinal) { "ok", "warn", "error", "info", "unknown" };

    /// <summary>Validates <paramref name="content"/> for <paramref name="kind"/>.</summary>
    public static CanvasValidation Validate(CanvasWidgetKind kind, string? content)
    {
        if (content is null)
        {
            return CanvasValidation.Refuse("content is required.");
        }

        if (!Validators.TryGetValue(kind, out var validator))
        {
            return CanvasValidation.Refuse($"unknown widget kind. Use one of: {CanvasWidgetKinds.NameList}.");
        }

        if (Encoding.UTF8.GetByteCount(content) > CanvasLimits.MaxContentBytes)
        {
            return CanvasValidation.Refuse(
                $"content is larger than {CanvasLimits.MaxContentBytes / 1024} KB. It was not stored; send a smaller widget (it is never truncated).");
        }

        return validator(content);
    }

    /// <summary>Validates a title: non-blank and at most <paramref name="maxLength"/> characters.</summary>
    public static CanvasValidation ValidateTitle(string? title, int maxLength = CanvasLimits.MaxTitleLength)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return CanvasValidation.Refuse("title is required.");
        }

        return title.Trim().Length > maxLength
            ? CanvasValidation.Refuse($"title is longer than {maxLength} characters.")
            : CanvasValidation.Valid;
    }

    /// <summary>True for an absolute http(s) (or https only) URL with a host, no userinfo, no control characters.</summary>
    public static bool IsAllowedUrl(string? value, bool httpsOnly)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > CanvasLimits.MaxUrlLength || value != value.Trim()
            || value.Any(char.IsControl))
        {
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps || (!httpsOnly && uri.Scheme == Uri.UriSchemeHttp);
    }

    /// <summary>True for a blob id as the upload path mints them: letters, digits, <c>-</c> and <c>_</c>, 8 to 64 characters.</summary>
    public static bool IsValidBlobId(string? id) => id is not null && BlobIdPattern().IsMatch(id);

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")]
    private static partial Regex BlobIdPattern();

    private static CanvasValidation ValidateText(string content, int maxBytes, string label)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return CanvasValidation.Refuse($"{label} content is empty.");
        }

        return Encoding.UTF8.GetByteCount(content) > maxBytes
            ? CanvasValidation.Refuse($"{label} content is larger than {maxBytes / 1024} KB. It was not stored (never truncated).")
            : CanvasValidation.Valid;
    }

    private static CanvasValidation ValidateUrlWidget(string content)
        => IsAllowedUrl(content, httpsOnly: false)
            ? CanvasValidation.Valid
            : CanvasValidation.Refuse("url content must be one absolute http or https URL, at most 2048 characters, no spaces. Other schemes (javascript:, data:, file:) are refused.");

    private static bool TryParseJson(string content, out JsonDocument? doc, out CanvasValidation refusal)
    {
        doc = null;
        refusal = CanvasValidation.Valid;
        try
        {
            doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = CanvasLimits.MaxJsonDepth });
            return true;
        }
        catch (JsonException)
        {
            refusal = CanvasValidation.Refuse("content is not valid JSON (or is nested deeper than 16 levels).");
            return false;
        }
    }

    private static string? StringProp(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static CanvasValidation ValidateStatus(string content)
    {
        if (!TryParseJson(content, out var doc, out var refusal))
        {
            return refusal;
        }

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return CanvasValidation.Refuse("status content must be a JSON object: {\"state\":\"ok\",\"label\":\"...\"}.");
            }

            var state = StringProp(root, "state");
            if (state is null || !StatusStates.Contains(state))
            {
                return CanvasValidation.Refuse("status state must be one of: ok, warn, error, info, unknown.");
            }

            var label = StringProp(root, "label");
            if (string.IsNullOrWhiteSpace(label) || label.Length > CanvasLimits.MaxStatusLabelChars)
            {
                return CanvasValidation.Refuse($"status label is required, at most {CanvasLimits.MaxStatusLabelChars} characters.");
            }

            var detail = StringProp(root, "detail");
            return root.TryGetProperty("detail", out _) && (detail is null || detail.Length > CanvasLimits.MaxStatusDetailChars)
                ? CanvasValidation.Refuse($"status detail must be a string of at most {CanvasLimits.MaxStatusDetailChars} characters.")
                : CanvasValidation.Valid;
        }
    }

    private static CanvasValidation ValidateTable(string content)
    {
        if (!TryParseJson(content, out var doc, out var refusal))
        {
            return refusal;
        }

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("columns", out var columns) || columns.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                return CanvasValidation.Refuse("table content must be {\"columns\":[\"A\",\"B\"],\"rows\":[[\"1\",\"2\"]]}.");
            }

            var colCount = columns.GetArrayLength();
            if (colCount is 0 or > CanvasLimits.MaxTableColumns)
            {
                return CanvasValidation.Refuse($"table needs 1 to {CanvasLimits.MaxTableColumns} columns.");
            }

            if (rows.GetArrayLength() > CanvasLimits.MaxTableRows)
            {
                return CanvasValidation.Refuse($"table has more than {CanvasLimits.MaxTableRows} rows. Nothing was stored (never truncated).");
            }

            return columns.EnumerateArray().Any(c => !IsScalar(c, allowNull: false))
                ? CanvasValidation.Refuse("table column headers must be strings or numbers.")
                : ValidateTableRows(rows, colCount, columns);
        }
    }

    private static CanvasValidation ValidateTableRows(JsonElement rows, int colCount, JsonElement columns)
    {
        if (columns.EnumerateArray().Any(c => CellText(c).Length > CanvasLimits.MaxTableCellChars))
        {
            return CanvasValidation.Refuse($"a column header is longer than {CanvasLimits.MaxTableCellChars} characters.");
        }

        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != colCount)
            {
                return CanvasValidation.Refuse($"every table row must be an array with exactly {colCount} cells (one per column).");
            }

            var bad = ValidateTableRow(row);
            if (!bad.IsValid)
            {
                return bad;
            }
        }

        return CanvasValidation.Valid;
    }

    private static CanvasValidation ValidateTableRow(JsonElement row)
    {
        foreach (var cell in row.EnumerateArray())
        {
            if (!IsScalar(cell, allowNull: true))
            {
                return CanvasValidation.Refuse("table cells must be strings, numbers, booleans or null (no nested arrays or objects).");
            }

            if (CellText(cell).Length > CanvasLimits.MaxTableCellChars)
            {
                return CanvasValidation.Refuse($"a table cell is longer than {CanvasLimits.MaxTableCellChars} characters. Nothing was stored (never truncated).");
            }
        }

        return CanvasValidation.Valid;
    }

    private static bool IsScalar(JsonElement e, bool allowNull) => e.ValueKind switch
    {
        JsonValueKind.String or JsonValueKind.Number => true,
        JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => allowNull,
        _ => false,
    };

    private static string CellText(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText();

    // Mirrors richtext.js parseChart: a size cap on the source, an object with a string "type" and a "data",
    // and a point count summed over data.datasets[].data. Plain JSON, so nothing in it can execute.
    private static CanvasValidation ValidateChart(string content)
    {
        if (content.Length > CanvasLimits.MaxChartChars)
        {
            return CanvasValidation.Refuse($"chart config is larger than {CanvasLimits.MaxChartChars} characters. Nothing was stored.");
        }

        if (!TryParseJson(content, out var doc, out var refusal))
        {
            return refusal;
        }

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object || StringProp(root, "type") is null
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return CanvasValidation.Refuse("a chart needs a \"type\" (string) and a \"data\" object: a plain-JSON Chart.js config.");
            }

            return CountChartPoints(data) > CanvasLimits.MaxChartPoints
                ? CanvasValidation.Refuse($"chart has more than {CanvasLimits.MaxChartPoints} data points. Nothing was stored.")
                : CanvasValidation.Valid;
        }
    }

    private static int CountChartPoints(JsonElement data)
    {
        if (!data.TryGetProperty("datasets", out var datasets) || datasets.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        var points = 0;
        foreach (var ds in datasets.EnumerateArray())
        {
            if (ds.ValueKind == JsonValueKind.Object && ds.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array)
            {
                points += d.GetArrayLength();
            }
        }

        return points;
    }

    // Image content is a JSON object with EXACTLY one of {"url":"https://..."} or {"blobId":"..."}.
    private static CanvasValidation ValidateImage(string content)
    {
        if (!TryParseJson(content, out var doc, out var refusal))
        {
            return refusal;
        }

        using (doc)
        {
            var root = doc!.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return CanvasValidation.Refuse("image content must be {\"url\":\"https://...\"} or {\"blobId\":\"...\"}.");
            }

            var url = StringProp(root, "url");
            var blobId = StringProp(root, "blobId");
            if ((url is null) == (blobId is null))
            {
                return CanvasValidation.Refuse("image content needs exactly one of url (an https URL) or blobId (an uploaded image).");
            }

            if (url is not null)
            {
                return IsAllowedUrl(url, httpsOnly: true)
                    ? CanvasValidation.Valid
                    : CanvasValidation.Refuse("image url must be an absolute https URL (http, data:, javascript: and file: are refused).");
            }

            return IsValidBlobId(blobId)
                ? CanvasValidation.Valid
                : CanvasValidation.Refuse("image blobId is not a valid upload id.");
        }
    }
}
