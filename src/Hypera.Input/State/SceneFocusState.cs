using Hypera.Rendering;

namespace Hypera.Input.State;

/// <summary>
/// First-class scene focus discriminant separating the <c>INPUT</c> text box from console scene buttons.
/// </summary>
public enum SceneFocusKind : byte
{
    None = 0,
    InputBox = 1,
    ConsoleButton = 2,
}

/// <summary>
/// Snapshot representing where scene focus currently rests in the unified input model.
/// On-screen keyboard focus is tracked independently inside <see cref="Osk.OskSession"/>.
/// </summary>
public sealed record SceneFocusState(
    SceneFocusKind Kind,
    ConsoleFocusableTarget? Target = null)
{
    public static SceneFocusState None { get; } = new(SceneFocusKind.None);

    public static SceneFocusState InputBox { get; } = new(SceneFocusKind.InputBox);

    public static SceneFocusState FromButton(ConsoleFocusableTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new SceneFocusState(SceneFocusKind.ConsoleButton, target);
    }

    /// <summary>
    /// Selects the bottom-most row's leftmost focusable button (entry target when pressing Up from <c>InputBox</c>).
    /// </summary>
    public static ConsoleFocusableTarget? FindBottomButton(IReadOnlyList<ConsoleFocusableTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return ConsoleButtonNavigator.FindDefaultTarget(targets, NavigationDirection.Up);
    }

    /// <summary>
    /// Restores focus across scene refreshes (e.g. <c>TINPUTS</c> timeout redraws) by matching the exact
    /// target reference first, then falling back to matching <see cref="ConsoleFocusableTarget.Kind"/> and
    /// <see cref="ConsoleFocusableTarget.DisplayValue"/> with the nearest bounds center.
    /// </summary>
    public static ConsoleFocusableTarget? TryRestoreButtonFocus(
        IReadOnlyList<ConsoleFocusableTarget> targets,
        ConsoleFocusableTarget? previous)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (previous is null || targets.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < targets.Count; i++)
        {
            if (targets[i].Matches(previous))
            {
                return targets[i];
            }
        }

        string prevValue = previous.DisplayValue;
        float prevCx = previous.Bounds.X + (previous.Bounds.Width * 0.5f);
        float prevCy = previous.Bounds.Y + (previous.Bounds.Height * 0.5f);

        ConsoleFocusableTarget? best = null;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < targets.Count; i++)
        {
            ConsoleFocusableTarget cand = targets[i];
            if (cand.Kind != previous.Kind ||
                !string.Equals(cand.DisplayValue, prevValue, StringComparison.Ordinal))
            {
                continue;
            }

            float cx = cand.Bounds.X + (cand.Bounds.Width * 0.5f);
            float cy = cand.Bounds.Y + (cand.Bounds.Height * 0.5f);
            float dx = cx - prevCx;
            float dy = cy - prevCy;
            float distSq = (dx * dx) + (dy * dy);
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = cand;
            }
        }

        return best;
    }
}
