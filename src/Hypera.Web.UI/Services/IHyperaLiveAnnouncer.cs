namespace Hypera.Web.UI.Services;

public enum LiveAnnouncementPoliteness
{
    Polite = 0,
    Assertive = 1,
}

public interface IHyperaLiveAnnouncer
{
    string PoliteMessage { get; }

    string AssertiveMessage { get; }

    event Action? Changed;

    void Announce(
        string? message,
        LiveAnnouncementPoliteness politeness = LiveAnnouncementPoliteness.Polite,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null);

    void AnnouncePolite(
        string? message,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null);

    void AnnounceAssertive(
        string? message,
        bool forceRepeat = false,
        TimeSpan? throttle = null,
        string? throttleKey = null);

    void Clear(LiveAnnouncementPoliteness? politeness = null);
}
