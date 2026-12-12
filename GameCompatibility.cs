using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;

namespace CharaLib;

internal static class GameCompatibility
{
    internal const string Stable = "0.111.1";
    internal const string PreviousBeta = "0.114.0";
    internal const string Beta = "0.115.0";

    private static readonly Func<ProgressState, ModelId>? ReadPreferred =
        AccessTools.PropertyGetter(typeof(ProgressState), "PreferredStandardCharacter") is { } getter
            ? AccessTools.MethodDelegate<Func<ProgressState, ModelId>>(getter)
            : null;

    internal static string? CurrentVersion => ReleaseInfoManager.Instance.ReleaseInfo?.Version?.TrimStart('v');

    internal static bool Supports(string? version) => version is Stable or PreviousBeta or Beta;

#if CHARALIB_WORKSHOP
    internal static bool Workshop => true;
#else
    internal static bool Workshop => false;
#endif

    // Never promote preview-only imports to trusted code when switching distributions.
    internal static string LibraryPath => Workshop ? "user://character-card-previews-" + CurrentVersion
        : CurrentVersion == PreviousBeta
        ? "user://character-cards"
        : "user://character-cards-" + CurrentVersion;

    internal static ModelId PreferredCharacter =>
        ReadPreferred?.Invoke(SaveManager.Instance.Progress) ?? ModelId.none;
}
