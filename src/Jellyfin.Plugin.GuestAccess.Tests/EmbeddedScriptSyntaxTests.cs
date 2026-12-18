using System.Reflection;
using System.Text.RegularExpressions;
using Acornima;
using Jellyfin.Plugin.GuestAccess.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.GuestAccess.Tests;

/// <summary>
/// Every script the plugin ships is parsed, so a typo in the client script, the
/// dashboard page or the link-opening page fails the build instead of a browser.
/// </summary>
public sealed class EmbeddedScriptSyntaxTests
{
    private static readonly Assembly PluginAssembly = typeof(Plugin).Assembly;

    [Fact]
    public void TheClientScriptParses()
    {
        Parse(ReadResource(".Web.guestaccess.js"));
    }

    [Fact]
    public void TheDashboardScriptsParse()
    {
        var html = ReadResource(".Web.configPage.html");
        var scripts = ScriptBodies(html);
        Assert.NotEmpty(scripts);
        foreach (var script in scripts)
        {
            Parse(script);
        }
    }

    [Fact]
    public void TheOpenPageScriptParses()
    {
        var context = new DefaultHttpContext();
        context.Request.PathBase = "/jf";
        var scripts = ScriptBodies(ShareLinkRedemptionService.BuildOpenPageHtml(context.Request, "abc"));
        Assert.Single(scripts);
        Parse(scripts[0]);
    }

    private static void Parse(string source)
    {
        var parser = new Parser(new ParserOptions { EcmaVersion = EcmaVersion.ES2022 });
        parser.ParseScript(source);
    }

    private static List<string> ScriptBodies(string html)
    {
        return Regex.Matches(html, @"<script[^>]*>(.*?)</script>", RegexOptions.Singleline)
            .Select(match => match.Groups[1].Value)
            .Where(body => !string.IsNullOrWhiteSpace(body))
            .ToList();
    }

    private static string ReadResource(string suffix)
    {
        var name = PluginAssembly.GetManifestResourceNames().Single(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        using var stream = PluginAssembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
