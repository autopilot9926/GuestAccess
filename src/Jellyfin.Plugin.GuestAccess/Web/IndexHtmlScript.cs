using System;

namespace Jellyfin.Plugin.GuestAccess.Web;

/// <summary>
/// The client script tag and how it goes into the web client's index.html. Every
/// way the tag gets in (the file on disk, the serving middleware, File
/// Transformation) goes through here, so the page never ends up with two.
/// </summary>
public static class IndexHtmlScript
{
    /// <summary>What marks a page that already loads the script, however it got there.</summary>
    public const string Marker = "GuestAccess/ClientScript";

    /// <summary>The comment that opens the tag block.</summary>
    public const string Begin = "<!-- GuestAccess:begin -->";

    /// <summary>The comment that closes the tag block.</summary>
    public const string End = "<!-- GuestAccess:end -->";

    /// <summary>The block that is added, script tag included.</summary>
    public const string Snippet = "\n" + Begin + "\n<script src=\"../GuestAccess/ClientScript\" defer></script>\n" + End + "\n";

    /// <summary>Whether the page already loads the script.</summary>
    public static bool IsPresent(string html) => html.Contains(Marker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the page with the script tag before its closing body tag, or
    /// unchanged when it is already there.
    /// </summary>
    public static string AddTo(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (IsPresent(html))
        {
            return html;
        }

        var bodyIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyIndex >= 0 ? html.Insert(bodyIndex, Snippet) : html + Snippet;
    }

    /// <summary>Removes the block this plugin writes, leaving the page as it was before.</summary>
    /// <param name="html">The page.</param>
    /// <returns>The page without the block.</returns>
    public static string RemoveFrom(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        var start = html.IndexOf(Begin, StringComparison.Ordinal);
        var end = html.IndexOf(End, StringComparison.Ordinal);
        if (start < 0 || end < start)
        {
            return html;
        }

        end += End.Length;
        if (start > 0 && html[start - 1] == '\n')
        {
            start--;
        }

        if (end < html.Length && html[end] == '\n')
        {
            end++;
        }

        return html.Remove(start, end - start);
    }
}
