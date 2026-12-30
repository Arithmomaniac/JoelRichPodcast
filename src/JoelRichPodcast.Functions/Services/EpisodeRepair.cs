using JoelRichPodcast.Functions.Models;

namespace JoelRichPodcast.Functions.Services;

/// <summary>Fixes stored episodes written before titles and TorahAnytime URLs were corrected.</summary>
public static class EpisodeRepair
{
    private const string DescriptionSeparator = " — ";

    /// <summary>Restores the roundup title and repairs TorahAnytime enclosure URLs in place.</summary>
    /// <returns><see langword="true"/> when the episode changed.</returns>
    /// <remarks>
    /// The stored description always starts with the roundup's link title, so it is the source for
    /// titles that were taken from the resolver instead.
    /// </remarks>
    public static bool Repair(EpisodeEntity episode)
    {
        var changed = false;

        if (RoundupTitle(episode) is { } title && title != episode.Title)
        {
            episode.Title = title;
            changed = true;
        }

        if (RepairTorahAnytimeUrl(episode.AudioUrl) is { } url && url != episode.AudioUrl)
        {
            episode.AudioUrl = url;
            changed = true;
        }

        return changed;
    }

    private static string? RoundupTitle(EpisodeEntity episode)
    {
        var description = episode.Description;
        if (string.IsNullOrWhiteSpace(description)
            || description == episode.Title
            || (episode.Title is not null
                && description.StartsWith(episode.Title + DescriptionSeparator, StringComparison.Ordinal)))
            return null;

        var separator = description.IndexOf(DescriptionSeparator, StringComparison.Ordinal);
        return separator < 0 ? description : description[..separator];
    }

    // torah-dl strips backslashes from TorahAnytime's page JSON, so "\u0026" arrives as "u0026".
    private static string? RepairTorahAnytimeUrl(string? audioUrl)
    {
        if (audioUrl is null
            || !Uri.TryCreate(audioUrl, UriKind.Absolute, out var uri)
            || !uri.Host.EndsWith("torahanytime.com", StringComparison.OrdinalIgnoreCase))
            return null;

        var query = audioUrl.IndexOf('?');
        return query < 0
            ? null
            : audioUrl[..query] + audioUrl[query..].Replace("u0026", "&", StringComparison.Ordinal);
    }
}
