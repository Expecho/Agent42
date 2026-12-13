using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Canvas widget content validation (AC1): every kind valid and invalid, over-cap REFUSED never truncated.</summary>
public sealed class CanvasWidgetValidatorTests
{
    public static TheoryData<CanvasWidgetKind, string> ValidContent => new()
    {
        { CanvasWidgetKind.Markdown, "# Heading\n- item" },
        { CanvasWidgetKind.Text, "A short note." },
        { CanvasWidgetKind.Status, "{\"state\":\"ok\",\"label\":\"Build\",\"detail\":\"passed\"}" },
        { CanvasWidgetKind.Status, "{\"state\":\"unknown\",\"label\":\"x\"}" },
        { CanvasWidgetKind.Url, "https://example.com/report" },
        { CanvasWidgetKind.Url, "http://example.com" },
        { CanvasWidgetKind.Table, "{\"columns\":[\"Name\",\"Count\"],\"rows\":[[\"apples\",3],[\"pears\",null]]}" },
        { CanvasWidgetKind.Chart, "{\"type\":\"bar\",\"data\":{\"labels\":[\"a\"],\"datasets\":[{\"data\":[1,2,3]}]}}" },
        { CanvasWidgetKind.Diagram, "flowchart TD\n  A --> B" },
        { CanvasWidgetKind.Image, "{\"url\":\"https://example.com/p.png\"}" },
        { CanvasWidgetKind.Image, "{\"blobId\":\"abc12345-def\"}" },
        { CanvasWidgetKind.Html, "<h1>Hi</h1><script>1+1</script>" },
        { CanvasWidgetKind.Metric, "{\"label\":\"Tests\",\"value\":3}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"Tests failing\",\"value\":3,\"unit\":\"tests\",\"delta\":-2,\"good\":\"down\",\"trend\":[9,7,5,3]}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"Size\",\"value\":\"1.2 GB\",\"delta\":\"+5%\",\"trend\":[]}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":\"n/a\",\"extra\":{\"any\":[1]}}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"Run tests\",\"state\":\"todo\"}]}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\",\"code\":\"var x = 1;\\nvar y = 2;\",\"filename\":\"Program.cs\"}" },
        { CanvasWidgetKind.Question, "{\"prompt\":\"Deploy 1.4 to prod?\",\"type\":\"choice\",\"choices\":[{\"id\":\"yes\",\"label\":\"Yes\"},{\"id\":\"no\",\"label\":\"No\"}],\"expiresInMinutes\":60}" },
        { CanvasWidgetKind.Question, "{\"prompt\":\"Ticket\",\"type\":\"form\",\"fields\":[{\"id\":\"ticket\",\"label\":\"Ticket number\",\"kind\":\"text\",\"required\":true},{\"id\":\"env\",\"label\":\"Env\",\"kind\":\"select\",\"options\":[\"dev\",\"prod\"]}],\"extra\":1}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":52.37,\"lng\":4.89},\"zoom\":12}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":-90,\"lng\":180,\"label\":\"Z\"},{\"lat\":0,\"lng\":0}],\"type\":\"hybrid\",\"path\":[{\"lat\":1,\"lng\":2}],\"extra\":true}" },
        { CanvasWidgetKind.Code, "{\"language\":\"diff\",\"code\":\"@@ -1 +1 @@\\n-old\\n+new\\n\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"some-unknown+lang\",\"code\":\"x\",\"filename\":null,\"extra\":1}" },
        { CanvasWidgetKind.Code, "{\"language\":\"text\",\"code\":\"" + string.Concat(Enumerable.Repeat("a\\r\\n", 2000)) + "\"}" },
        { CanvasWidgetKind.Checklist, "{\"title\":\"Release\",\"items\":[{\"text\":\"a\",\"state\":\"done\",\"note\":\"ok\"},{\"text\":\"b\",\"state\":\"doing\"},{\"text\":\"c\",\"state\":\"failed\"}],\"progress\":0.4}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"done\"}],\"progress\":1,\"extra\":true}" },
        { CanvasWidgetKind.Log, "started build\ntests 120/400\ndone" },
        { CanvasWidgetKind.Log, "one line with a trailing newline\n" },
        { CanvasWidgetKind.Log, "a\r\nb\r\n" },
        { CanvasWidgetKind.Log, string.Join('\n', Enumerable.Repeat("x", CanvasLimits.MaxLogLines)) },
        { CanvasWidgetKind.Log, new string('x', CanvasLimits.MaxLogLineChars) },
        { CanvasWidgetKind.Log, new string('x', CanvasLimits.MaxLogLineChars) + "\r\nnext" },
    };

    public static TheoryData<CanvasWidgetKind, string> InvalidContent => new()
    {
        { CanvasWidgetKind.Markdown, "   " },
        { CanvasWidgetKind.Text, "" },
        { CanvasWidgetKind.Html, "" },
        { CanvasWidgetKind.Diagram, " " },
        { CanvasWidgetKind.Status, "not json" },
        { CanvasWidgetKind.Status, "[]" },
        { CanvasWidgetKind.Status, "{\"state\":\"great\",\"label\":\"x\"}" },
        { CanvasWidgetKind.Status, "{\"state\":\"ok\"}" },
        { CanvasWidgetKind.Status, "{\"state\":\"ok\",\"label\":\"x\",\"detail\":5}" },
        { CanvasWidgetKind.Url, "javascript:alert(1)" },
        { CanvasWidgetKind.Url, "data:text/html,<script>1</script>" },
        { CanvasWidgetKind.Url, "file:///etc/passwd" },
        { CanvasWidgetKind.Url, "ftp://example.com" },
        { CanvasWidgetKind.Url, "example.com" },
        { CanvasWidgetKind.Url, "https://user:pw@example.com" },
        { CanvasWidgetKind.Url, "https://exa mple.com" },
        { CanvasWidgetKind.Table, "{\"columns\":[],\"rows\":[]}" },
        { CanvasWidgetKind.Table, "{\"columns\":[\"a\"]}" },
        { CanvasWidgetKind.Table, "{\"columns\":[\"a\",\"b\"],\"rows\":[[\"1\"]]}" },
        { CanvasWidgetKind.Table, "{\"columns\":[\"a\"],\"rows\":[[[1]]]}" },
        { CanvasWidgetKind.Table, "{\"columns\":[\"a\"],\"rows\":[[{\"x\":1}]]}" },
        { CanvasWidgetKind.Chart, "{\"data\":{}}" },
        { CanvasWidgetKind.Chart, "{\"type\":\"bar\"}" },
        { CanvasWidgetKind.Chart, "[1,2]" },
        { CanvasWidgetKind.Chart, "{\"type\":\"bar\",\"data\":{" },
        { CanvasWidgetKind.Image, "{\"url\":\"http://example.com/p.png\"}" },
        { CanvasWidgetKind.Image, "{\"url\":\"data:image/png;base64,AAAA\"}" },
        { CanvasWidgetKind.Image, "{\"url\":\"javascript:alert(1)\"}" },
        { CanvasWidgetKind.Image, "{\"url\":\"https://example.com/p.png\",\"blobId\":\"abc12345\"}" },
        { CanvasWidgetKind.Image, "{}" },
        { CanvasWidgetKind.Image, "{\"blobId\":\"../etc/passwd\"}" },
        { CanvasWidgetKind.Image, "https://example.com/p.png" },
        { CanvasWidgetKind.Metric, "[]" },
        { CanvasWidgetKind.Metric, "{\"value\":3}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\"}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":null}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":true}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"" + new string('a', 101) + "\",\"value\":1}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":\"" + new string('a', 41) + "\"}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"delta\":\"" + new string('a', 41) + "\"}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"unit\":\"" + new string('a', 17) + "\"}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1e999}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":111111111111111111111111111111111}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"good\":\"sideways\"}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"trend\":[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"trend\":[1,\"2\"]}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"trend\":[1e999]}" },
        { CanvasWidgetKind.Metric, "{\"label\":\"x\",\"value\":1,\"trend\":5}" },
        { CanvasWidgetKind.Checklist, "[]" },
        { CanvasWidgetKind.Code, "[]" },
        { CanvasWidgetKind.Question, "[]" },
        { CanvasWidgetKind.Question, "{}" },
        { CanvasWidgetKind.Question, "{\"prompt\":\"x\",\"type\":\"choice\",\"choices\":[{\"id\":\"a\",\"label\":\"A\"}]}" },
        { CanvasWidgetKind.Question, "{\"prompt\":\"x\",\"type\":\"form\",\"fields\":[{\"id\":\"p\",\"label\":\"Password\",\"kind\":\"password\"}]}" },
        { CanvasWidgetKind.Map, "[]" },
        { CanvasWidgetKind.Map, "{}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":1,\"lng\":1}}" },
        { CanvasWidgetKind.Map, "{\"zoom\":5,\"path\":[{\"lat\":1,\"lng\":1}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":91,\"lng\":0}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":0,\"lng\":181}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":\"1\",\"lng\":0}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":0,\"lng\":0,\"label\":\"a\"}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":0,\"lng\":0,\"label\":\"AB\"}]}" },
        { CanvasWidgetKind.Map, "{\"markers\":[{\"lat\":0,\"lng\":0,\"label\":\"|\"}]}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":0,\"lng\":0},\"zoom\":22}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":0,\"lng\":0},\"zoom\":1.5}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":0,\"lng\":0},\"zoom\":1,\"type\":\"streetview\"}" },
        { CanvasWidgetKind.Map, "{\"markers\":[" + string.Join(',', Enumerable.Repeat("{\"lat\":1,\"lng\":1}", 51)) + "]}" },
        { CanvasWidgetKind.Map, "{\"center\":{\"lat\":0,\"lng\":0},\"zoom\":1,\"path\":[" + string.Join(',', Enumerable.Repeat("{\"lat\":1,\"lng\":1}", 201)) + "]}" },
        { CanvasWidgetKind.Code, "{}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\"}" },
        { CanvasWidgetKind.Code, "{\"code\":\"x\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\",\"code\":\"\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\",\"code\":5}" },
        { CanvasWidgetKind.Code, "{\"language\":\"mermaid\",\"code\":\"flowchart TD\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"chart\",\"code\":\"{}\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"C#\",\"code\":\"x\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"" + new string('a', 21) + "\",\"code\":\"x\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\",\"code\":\"x\",\"filename\":5}" },
        { CanvasWidgetKind.Code, "{\"language\":\"csharp\",\"code\":\"x\",\"filename\":\"" + new string('a', 201) + "\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"text\",\"code\":\"" + string.Concat(Enumerable.Repeat("a\\n", 2001)) + "\"}" },
        { CanvasWidgetKind.Code, "{\"language\":\"text\",\"code\":\"" + new string('a', 70_000) + "\"}" },
        { CanvasWidgetKind.Checklist, "{}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[" + string.Join(',', Enumerable.Repeat("{\"text\":\"a\",\"state\":\"todo\"}", 51)) + "]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[\"a\"]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"paused\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"   \",\"state\":\"todo\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"state\":\"todo\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"" + new string('a', 201) + "\",\"state\":\"todo\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"todo\",\"note\":\"" + new string('a', 201) + "\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"title\":\"" + new string('a', 101) + "\",\"items\":[{\"text\":\"a\",\"state\":\"todo\"}]}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"todo\"}],\"progress\":1.2}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"todo\"}],\"progress\":-0.1}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"todo\"}],\"progress\":\"0.5\"}" },
        { CanvasWidgetKind.Checklist, "{\"items\":[{\"text\":\"a\",\"state\":\"todo\"}],\"progress\":1e999}" },
        { CanvasWidgetKind.Log, "" },
        { CanvasWidgetKind.Log, "  \n \n" },
        { CanvasWidgetKind.Log, string.Join('\n', Enumerable.Repeat("x", CanvasLimits.MaxLogLines + 1)) },
        { CanvasWidgetKind.Log, new string('x', CanvasLimits.MaxLogLineChars + 1) },
        { CanvasWidgetKind.Log, "ok\n" + new string('x', CanvasLimits.MaxLogLineChars + 1) },
        { CanvasWidgetKind.Log, string.Join('\n', Enumerable.Repeat(new string('x', CanvasLimits.MaxLogLineChars), 66)) },
    };

    [Theory]
    [MemberData(nameof(ValidContent))]
    public void Valid_Content_Is_Accepted(CanvasWidgetKind kind, string content)
    {
        var result = CanvasWidgetValidator.Validate(kind, content);

        Assert.True(result.IsValid, result.Refusal);
        Assert.Null(result.Refusal);
    }

    [Theory]
    [MemberData(nameof(InvalidContent))]
    public void Invalid_Content_Is_Refused_With_A_Message(CanvasWidgetKind kind, string content)
    {
        var result = CanvasWidgetValidator.Validate(kind, content);

        Assert.False(result.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(result.Refusal));
        Assert.DoesNotContain('\'', result.Refusal!);
    }

    [Fact]
    public void LogText_NormalizesEveryLineEnding_AndIgnoresOneTrailingNewline()
    {
        Assert.Equal("a\nb\nc\nd", CanvasLogText.Normalize("a\r\nb\rc\nd"));
        Assert.Equal(["a", "b"], CanvasLogText.Lines("a\nb\n"));
        Assert.Equal(["a", "", "b"], CanvasLogText.Lines("a\n\nb"));
        Assert.Empty(CanvasLogText.Lines(""));
    }

    [Fact]
    public void OnlyTheLogAndTheQuestion_KeepNoHistory()
    {
        Assert.False(CanvasWidgetKinds.KeepsHistory("log"));
        Assert.False(CanvasWidgetKinds.KeepsHistory("question"));
        Assert.All(CanvasWidgetKinds.All.Where(k => k is not (CanvasWidgetKind.Log or CanvasWidgetKind.Question)), k => Assert.True(CanvasWidgetKinds.KeepsHistory(CanvasWidgetKinds.Name(k))));
        Assert.True(CanvasWidgetKinds.KeepsHistory("no-such-kind"));
    }

    [Fact]
    public void Null_Content_Is_Refused()
        => Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Text, null).IsValid);

    [Fact]
    public void Every_Kind_Has_A_Validator()
    {
        foreach (var kind in CanvasWidgetKinds.All)
        {
            var result = CanvasWidgetValidator.Validate(kind, "x");
            Assert.DoesNotContain("unknown widget kind", result.Refusal ?? "");
        }
    }

    [Theory]
    [InlineData(CanvasWidgetKind.Markdown)]
    [InlineData(CanvasWidgetKind.Html)]
    public void Content_Over_The_Byte_Cap_Is_Refused_Not_Truncated(CanvasWidgetKind kind)
    {
        var atCap = new string('a', CanvasLimits.MaxContentBytes);
        var over = atCap + "a";

        Assert.True(CanvasWidgetValidator.Validate(kind, atCap).IsValid);
        var refused = CanvasWidgetValidator.Validate(kind, over);
        Assert.False(refused.IsValid);
        Assert.Contains("never truncated", refused.Refusal);
    }

    [Fact]
    public void Byte_Cap_Counts_Utf8_Bytes_Not_Characters()
    {
        // 2 bytes per character: half the characters already exceed the cap.
        var content = new string('é', (CanvasLimits.MaxContentBytes / 2) + 1);

        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Markdown, content).IsValid);
    }

    [Fact]
    public void Text_And_Diagram_Have_Tighter_Caps()
    {
        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Text, new string('a', CanvasLimits.MaxTextBytes)).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Text, new string('a', CanvasLimits.MaxTextBytes + 1)).IsValid);
        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Diagram, new string('a', CanvasLimits.MaxDiagramBytes)).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Diagram, new string('a', CanvasLimits.MaxDiagramBytes + 1)).IsValid);
    }

    [Fact]
    public void Table_Row_And_Column_Caps_Refuse_Rather_Than_Truncate()
    {
        static string Table(int cols, int rows)
        {
            var header = string.Join(",", Enumerable.Range(0, cols).Select(i => $"\"c{i}\""));
            var row = "[" + string.Join(",", Enumerable.Repeat("1", cols)) + "]";
            return "{\"columns\":[" + header + "],\"rows\":[" + string.Join(",", Enumerable.Repeat(row, rows)) + "]}";
        }

        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Table, Table(CanvasLimits.MaxTableColumns, CanvasLimits.MaxTableRows)).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Table, Table(CanvasLimits.MaxTableColumns + 1, 1)).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Table, Table(2, CanvasLimits.MaxTableRows + 1)).IsValid);
    }

    [Fact]
    public void Table_Cell_Over_The_Cap_Is_Refused()
    {
        var ok = "{\"columns\":[\"a\"],\"rows\":[[\"" + new string('x', CanvasLimits.MaxTableCellChars) + "\"]]}";
        var over = "{\"columns\":[\"a\"],\"rows\":[[\"" + new string('x', CanvasLimits.MaxTableCellChars + 1) + "\"]]}";

        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Table, ok).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Table, over).IsValid);
    }

    [Fact]
    public void Chart_Point_Cap_Counts_All_Datasets()
    {
        static string Chart(int perDataset, int datasets)
        {
            var data = "[" + string.Join(",", Enumerable.Repeat("1", perDataset)) + "]";
            var sets = string.Join(",", Enumerable.Repeat("{\"data\":" + data + "}", datasets));
            return "{\"type\":\"line\",\"data\":{\"datasets\":[" + sets + "]}}";
        }

        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Chart, Chart(2500, 2)).IsValid);
        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Chart, Chart(2501, 2)).IsValid);
    }

    [Fact]
    public void Chart_Config_Over_The_Char_Cap_Is_Refused()
    {
        var huge = "{\"type\":\"bar\",\"data\":{},\"pad\":\"" + new string('a', CanvasLimits.MaxChartChars) + "\"}";

        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Chart, huge).IsValid);
    }

    [Fact]
    public void Deeply_Nested_Json_Is_Refused()
    {
        var nested = string.Concat(Enumerable.Repeat("[", 40)) + string.Concat(Enumerable.Repeat("]", 40));

        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Chart, nested).IsValid);
    }

    [Fact]
    public void Url_Over_The_Length_Cap_Is_Refused()
    {
        var url = "https://example.com/" + new string('a', CanvasLimits.MaxUrlLength);

        Assert.False(CanvasWidgetValidator.Validate(CanvasWidgetKind.Url, url).IsValid);
    }

    [Theory]
    [InlineData("https://example.com/a.png", true)]
    [InlineData("http://example.com/a.png", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("//example.com/a.png", false)]
    [InlineData(" https://example.com", false)]
    [InlineData(null, false)]
    public void IsAllowedUrl_HttpsOnly(string? url, bool expected)
        => Assert.Equal(expected, CanvasWidgetValidator.IsAllowedUrl(url, httpsOnly: true));

    [Theory]
    [InlineData("abcdefgh", true)]
    [InlineData("abc", false)]
    [InlineData("has space 123", false)]
    [InlineData("../../x1234567", false)]
    [InlineData(null, false)]
    public void IsValidBlobId(string? id, bool expected)
        => Assert.Equal(expected, CanvasWidgetValidator.IsValidBlobId(id));

    [Theory]
    [InlineData("Revenue", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void Title_Is_Required(string? title, bool expected)
        => Assert.Equal(expected, CanvasWidgetValidator.ValidateTitle(title).IsValid);

    [Fact]
    public void Title_Over_The_Cap_Is_Refused()
    {
        Assert.True(CanvasWidgetValidator.ValidateTitle(new string('a', CanvasLimits.MaxTitleLength)).IsValid);
        Assert.False(CanvasWidgetValidator.ValidateTitle(new string('a', CanvasLimits.MaxTitleLength + 1)).IsValid);
    }

    [Theory]
    [InlineData("markdown", true, CanvasWidgetKind.Markdown)]
    [InlineData(" HTML ", true, CanvasWidgetKind.Html)]
    [InlineData("Chart", true, CanvasWidgetKind.Chart)]
    [InlineData("3", false, default(CanvasWidgetKind))]
    [InlineData("-1", false, default(CanvasWidgetKind))]
    [InlineData("video", false, default(CanvasWidgetKind))]
    [InlineData("", false, default(CanvasWidgetKind))]
    [InlineData(null, false, default(CanvasWidgetKind))]
    public void Kind_Parse(string? value, bool ok, CanvasWidgetKind expected)
    {
        Assert.Equal(ok, CanvasWidgetKinds.TryParse(value, out var kind));
        Assert.Equal(expected, kind);
    }

    [Fact]
    public void Metric_Trend_At_The_Point_Cap_Is_Accepted()
    {
        var trend = string.Join(',', Enumerable.Repeat("1", CanvasLimits.MaxMetricTrendPoints));

        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Metric, $"{{\"label\":\"x\",\"value\":1,\"trend\":[{trend}]}}").IsValid);
    }

    [Fact]
    public void Checklist_At_The_Item_Cap_Is_Accepted()
    {
        var items = string.Join(',', Enumerable.Repeat("{\"text\":\"a\",\"state\":\"todo\"}", CanvasLimits.MaxChecklistItems));

        Assert.True(CanvasWidgetValidator.Validate(CanvasWidgetKind.Checklist, $"{{\"items\":[{items}]}}").IsValid);
    }

    [Fact]
    public void Tool_Descriptions_Carry_An_Example_For_Every_Kind()
    {
        foreach (var kind in CanvasWidgetKinds.All)
        {
            Assert.Contains(CanvasWidgetKinds.Name(kind) + ": ", CanvasToolDescriptions.CanvasAddWidget);
        }

        Assert.Contains("never from an argument", CanvasToolDescriptions.CanvasAddWidget);
    }
}
