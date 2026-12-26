using PDM.Core.Models;
using PDM.Core.Util;

namespace PDM.App.Services;

/// <summary>Decides whether a link from a phone belongs in PDM or in the browser.</summary>
public static class PhoneLinkRules
{
    /// <summary>
    /// True only when the link clearly is a file. Most links people share are pages, and a page opened in
    /// PDM is useless while a file opened in the browser still downloads, so every doubt means the browser.
    /// </summary>
    /// <param name="info">What the server said about the link, or null when it could not be asked.</param>
    public static bool IsClearlyAFile(RemoteFileInfo? info)
    {
        if (info is null || info.IsLikelyWebPage)
        {
            return false;
        }

        if (CategoryClassifier.Classify(info.SuggestedFileName) != DownloadCategory.General)
        {
            return true;
        }

        string type = info.ContentType?.Split(';')[0].Trim().ToLowerInvariant() ?? string.Empty;
        return type.StartsWith("video/", StringComparison.Ordinal) ||
               type.StartsWith("audio/", StringComparison.Ordinal) ||
               type.StartsWith("image/", StringComparison.Ordinal) ||
               type.StartsWith("application/", StringComparison.Ordinal) &&
               !type.EndsWith("json", StringComparison.Ordinal) &&
               !type.EndsWith("xml", StringComparison.Ordinal) &&
               !type.EndsWith("javascript", StringComparison.Ordinal);
    }
}
