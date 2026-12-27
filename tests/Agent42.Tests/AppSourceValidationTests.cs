using Agent42.Agents;

namespace Agent42.Tests;

public class AppSourceValidationTests
{
    [Theory]
    [InlineData("Console.WriteLine();")]
    [InlineData("#:package Humanizer.Core@2.14.1\nConsole.WriteLine();")]
    [InlineData("  #:package A.B-c@1.2.3.4-preview.1\r\nvar x = 1;")]
    [InlineData("#!/usr/bin/env dotnet\nvar x = 1;")]
    public void Accepts_exact_package_directives(string code) => Assert.Null(AppSourceValidation.Check(code));

    [Theory]
    [InlineData("#:sdk Microsoft.NET.Sdk.Web\nvar x = 1;")]
    [InlineData("#:property PublishAot=true\nvar x = 1;")]
    [InlineData("#:project ../x.csproj\nvar x = 1;")]
    [InlineData("#:package Humanizer\nvar x = 1;")]
    [InlineData("#:package Humanizer@2.*\nvar x = 1;")]
    [InlineData("#:package Humanizer@2.14\nvar x = 1;")]
    [InlineData("\uFEFF#:property A=b\nvar x = 1;")]
    [InlineData("var x = 1;\u2028#:property A=b")]
    [InlineData("var x = 1;\r#:property A=b")]
    [InlineData("")]
    public void Refuses_everything_else(string code) => Assert.NotNull(AppSourceValidation.Check(code));

    [Fact]
    public void Refuses_oversized_code() =>
        Assert.NotNull(AppSourceValidation.Check(new string('a', AppLimits.MaxCodeBytes + 1)));

    [Fact]
    public void Lists_the_direct_packages() =>
        Assert.Equal(["Humanizer.Core@2.14.1"], AppSourceValidation.Packages("#:package Humanizer.Core@2.14.1\nx();"));
}
