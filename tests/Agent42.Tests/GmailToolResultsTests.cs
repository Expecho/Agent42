using System.Text.Json;
using Agent42.Agents;
using Microsoft.Extensions.AI;

namespace Agent42.Tests;

/// <summary>AC 15: the parser maps each Gmail JSON shape, a notice, malformed JSON and the 8192 replacement notice.</summary>
public class GmailToolResultsTests
{
    [Fact]
    public void Parse_Thread_MapsMessages()
    {
        const string json = """{"thread":{"id":"t1","subject":"s","messages":[{"id":"m1","from":"a@x","date":"d","body":"hi"},{"id":"m2","from":"b@x","date":"d2","body":"yo"}],"truncated":false}}""";

        var result = GmailToolResults.ParseThread(json);

        Assert.True(result.Ok);
        Assert.Equal(["m1", "m2"], result.Value!.Select(m => m.Id));
        Assert.Equal("b@x", result.Value![1].From);
    }

    [Fact]
    public void Parse_Email_MapsLabels()
    {
        const string json = """{"message":{"id":"m1","threadId":"t1","from":"a","to":"b","subject":"S","date":"d","body":"B","labels":["INBOX","SENT"]}}""";

        var result = GmailToolResults.ParseEmail(json);

        Assert.True(result.Ok);
        Assert.Equal(["INBOX", "SENT"], result.Value!.Labels);
        Assert.Equal("t1", result.Value.ThreadId);
    }

    [Fact]
    public void Parse_Search_MapsHits()
    {
        const string json = """{"messages":[{"id":"m1","threadId":"t1","from":"a","subject":"S","snippet":"sn","date":"d","isUnread":true}]}""";

        var result = GmailToolResults.ParseSearch(json);

        Assert.True(result.Ok);
        Assert.Equal("sn", Assert.Single(result.Value!).Snippet);
    }

    [Fact]
    public void Parse_Notice_IsAFailureWithItsText()
    {
        var result = GmailToolResults.ParseThread("""{"notice":"Gmail refused the request."}""");

        Assert.False(result.Ok);
        Assert.Equal("Gmail refused the request.", result.Failure);
    }

    [Fact]
    public void Parse_TooLargeReplacementNotice_IsAFailure()
    {
        var result = GmailToolResults.ParseSearch("""{"notice":"That result was too large to return."}""");

        Assert.False(result.Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"other":1}""")]
    public void Parse_MalformedOrEmpty_IsAFailureNotAnException(string json)
    {
        Assert.False(GmailToolResults.ParseThread(json).Ok);
        Assert.False(GmailToolResults.ParseEmail(json).Ok);
        Assert.False(GmailToolResults.ParseSearch(json).Ok);
    }

    [Fact]
    public void Parse_Null_IsAFailure() => Assert.False(GmailToolResults.ParseSearch(null).Ok);

    [Fact]
    public void Parse_AcceptsTextContentAndJsonElement()
    {
        const string json = """{"messages":[{"id":"m1","threadId":"t","from":"a","subject":"S","snippet":"x","date":"d"}]}""";

        using var doc = JsonDocument.Parse(json);
        using var quoted = JsonDocument.Parse(JsonSerializer.Serialize(json));

        Assert.True(GmailToolResults.ParseSearch(new TextContent(json)).Ok);
        Assert.True(GmailToolResults.ParseSearch(doc.RootElement.Clone()).Ok);
        Assert.True(GmailToolResults.ParseSearch(quoted.RootElement.Clone()).Ok);
    }
}
