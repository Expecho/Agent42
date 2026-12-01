namespace Agent42.Tests;

/// <summary>
/// Guards the frontend half of the per-user timezone setting (clock-time reminders). The repo has no JS test runner, so
/// these assert on the source of the real <c>wwwroot</c>: the field exists and is bound, the silent autofill sends ONLY
/// <c>timeZone</c> (absent-means-keep, so it cannot wipe another preference), and a cleared field is never sent as "".
/// </summary>
[Collection("StaticAssets")]
public sealed class ProfileTimeZoneAssetsTests(StaticAssetsServerFixture fixture)
{
    [Fact]
    public async Task Preferences_HasTheTimeZoneControl_BoundInDom()
    {
        var index = await fixture.Client.GetStringAsync("/index.html");
        var dom = await fixture.Client.GetStringAsync("/js/dom.js");

        Assert.Contains("id=\"profileTimeZone\"", index);
        Assert.Contains("id=\"profileTimeZoneList\"", index);
        Assert.Contains("id=\"profileTimeZoneDeviceBtn\"", index);
        Assert.Contains("getElementById(\"profileTimeZone\")", dom);
        Assert.Contains("getElementById(\"profileTimeZoneList\")", dom);
        Assert.Contains("getElementById(\"profileTimeZoneDeviceBtn\")", dom);
    }

    [Fact]
    public async Task Autofill_SendsOnlyTheTimeZone_AndOnlyWhenNoneIsStored()
    {
        var profile = await fixture.Client.GetStringAsync("/js/profile.js");

        Assert.Contains("if (timeZoneAutofillTried || profile.timeZone) return;", profile);
        Assert.Contains("body: JSON.stringify({ timeZone: zone })", profile);
    }

    [Fact]
    public async Task Save_NeverSendsABlankTimeZone()
    {
        var profile = await fixture.Client.GetStringAsync("/js/profile.js");

        Assert.Contains("if (profileTimeZone.value.trim()) payload.timeZone = profileTimeZone.value.trim();", profile);
    }
}
