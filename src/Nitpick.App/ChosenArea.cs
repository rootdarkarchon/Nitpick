using Nitpick.Capture;
using Nitpick.Imaging;

namespace Nitpick.App;

/// <summary>What a capture or recording will show.</summary>
/// <param name="Area">In physical desktop pixels.</param>
/// <param name="Monitors">At least the monitors the area covers.</param>
/// <param name="Game">The game in the area, or null.</param>
/// <param name="GameProcessId">Set together with <paramref name="Game"/>.</param>
/// <param name="InFullscreenGame">Whether a fullscreen game had the focus, even if the area shows something else.</param>
internal sealed record ChosenArea(
    PixelRect Area, List<MonitorInfo> Monitors, GameIdentity? Game, int? GameProcessId, bool InFullscreenGame);
