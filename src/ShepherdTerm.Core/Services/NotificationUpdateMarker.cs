namespace ShepherdTerm.Core.Services;

/// <summary>
/// Marks an OSC notification (9 / 99 / 777) as an update that doesn't wait for a reply, the OSC
/// equivalent of <c>sterm notify --update</c>: the title or the body starts with <c>[update]</c>
/// (case-insensitive), e.g. <c>ESC ] 777;notify;[update] Claude;Tests passed BEL</c> or
/// <c>ESC ] 9;[update] Tests passed BEL</c>. The marker is removed from the text, and the pane is
/// not marked as needing you.
/// </summary>
public static class NotificationUpdateMarker
{
    public const string Marker = "[update]";

    /// <summary>True if <paramref name="title"/> or <paramref name="body"/> carries the marker; both are returned without it.</summary>
    public static bool TryStrip(string? title, string? body, out string strippedTitle, out string strippedBody)
    {
        strippedTitle = title ?? "";
        strippedBody = body ?? "";
        var found = false;
        if (Strip(ref strippedTitle)) found = true;
        if (Strip(ref strippedBody)) found = true;
        return found;
    }

    private static bool Strip(ref string value)
    {
        var trimmed = value.TrimStart();
        if (!trimmed.StartsWith(Marker, StringComparison.OrdinalIgnoreCase))
            return false;
        value = trimmed[Marker.Length..].TrimStart();
        return true;
    }
}
