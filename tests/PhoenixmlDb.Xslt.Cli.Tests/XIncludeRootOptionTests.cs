using System.Diagnostics;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Cli.Tests;

/// <summary>
/// --xinclude-root DIR (repeatable) turns XInclude on for the source document, and XInclude reads
/// local files only below the given folders. Without the option the source is read as before.
/// </summary>
public sealed class XIncludeRootOptionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phx-cli-xinclude").FullName;

    public XIncludeRootOptionTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "a"));
        Directory.CreateDirectory(Path.Combine(_dir, "b"));
        File.WriteAllText(Path.Combine(_dir, "count.xsl"), """
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/"><xsl:value-of select="count(//*:include)"/>|<xsl:value-of select="//p" separator=","/></xsl:template>
            </xsl:stylesheet>
            """);
        File.WriteAllText(Path.Combine(_dir, "a", "part.xml"), "<p>in-a</p>");
        File.WriteAllText(Path.Combine(_dir, "b", "other.xml"), "<p>in-b</p>");
        File.WriteAllText(Path.Combine(_dir, "a", "one.xml"),
            "<doc xmlns:xi='http://www.w3.org/2001/XInclude'><xi:include href='part.xml'/></doc>");
        File.WriteAllText(Path.Combine(_dir, "a", "two.xml"),
            "<doc xmlns:xi='http://www.w3.org/2001/XInclude'><xi:include href='part.xml'/><xi:include href='../b/other.xml'/></doc>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "xslt.dll");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _dir };
        start.ArgumentList.Add(cli);
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, (await output).Trim(), await error);
    }

    [Fact]
    public async Task An_include_below_the_root_is_read()
    {
        // A relative folder is taken from the working directory.
        var (exit, output, error) = await RunAsync("--xinclude-root", "a", "count.xsl", Path.Combine("a", "one.xml"));

        exit.Should().Be(0, error);
        output.Should().Be("0|in-a");
    }

    [Fact]
    public async Task An_include_outside_the_root_is_an_error_that_does_not_name_the_file()
    {
        var (exit, output, error) = await RunAsync("--xinclude-root", Path.Combine(_dir, "a"), "count.xsl", Path.Combine("a", "two.xml"));

        exit.Should().Be(2);
        output.Should().NotContain("in-b");
        error.Should().Contain("XInclude");
        error.Should().NotContain("other.xml");
        error.Should().NotContain(Path.Combine(_dir, "b"));
    }

    [Fact]
    public async Task Without_the_option_the_source_is_read_as_before()
    {
        var (exit, output, error) = await RunAsync("count.xsl", Path.Combine("a", "two.xml"));

        exit.Should().Be(0, error);
        output.Should().Be("2|");
    }

    [Fact]
    public async Task Each_of_two_roots_is_used()
    {
        var (exit, output, error) = await RunAsync(
            "--xinclude-root", Path.Combine(_dir, "a"), "--xinclude-root", Path.Combine(_dir, "b"),
            "count.xsl", Path.Combine("a", "two.xml"));

        exit.Should().Be(0, error);
        output.Should().Be("0|in-a,in-b");
    }

    [Fact]
    public async Task A_root_that_does_not_exist_is_a_usage_error()
    {
        var (exit, _, error) = await RunAsync("--xinclude-root", Path.Combine(_dir, "none"), "count.xsl", Path.Combine("a", "one.xml"));

        exit.Should().Be(1);
        error.Should().Contain("--xinclude-root");
    }
}
