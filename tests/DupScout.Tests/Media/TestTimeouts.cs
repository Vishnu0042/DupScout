using System.Runtime.CompilerServices;
using DupScout.Core.Analysis.Media;

namespace DupScout.Tests.Media;

/// <summary>
/// Root cause of the intermittent ffmpeg test failures (3.1.0 report): ffmpeg runs at below-normal priority with fixed wall-clock limits, and the test run
/// shares the CPU with other tests/builds, so a saturated machine starves ffmpeg until a limit kills it (reproduced with 24 busy processes). Tests get 8x the limits.
/// </summary>
internal static class TestTimeouts
{
    [ModuleInitializer] internal static void Init() => FfmpegRunner.TimeoutScale = 8;
}
