using System.Globalization;
using DupScout.Accuracy;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Cli.Usage);
    return 0;
}
try
{
    var rest = args.Skip(1).ToArray();
    return args[0].ToLowerInvariant() switch
    {
        "generate" => GenerateCommand.Run(rest),
        "evaluate" => EvaluateCommand.Run(rest),
        "perf" => PerfCommand.Run(rest),
        "libscan" => PerfCommand.LibraryScan(rest),
        "soak" => PerfCommand.Soak(rest),
        "libeval" => LibraryEvalCommand.Run(rest),
        "photo3gen" => Photo3Gen.Run(rest),
        "photo3eval" => Photo3EvalCommand.Run(rest),
        "photo3pairs" => Photo3PairsCommand.Run(rest),
        "photo3lsh" => Photo3LshCommand.Run(rest),
        "aibench" => AiBenchCommand.Run(rest),
        "gpudiag" => GpuDiagCommand.Run(rest),
        "aieval" => AiEvalCommand.Run(rest),
        "faceeval" => FaceEvalCommand.Run(rest),
        "facescan" => FaceEvalCommand.Scan(rest),
        "burstcheck" => BurstCheckCommand.Run(rest),
        "qualityeval" => QualityEvalCommand.Run(rest),
        "qualityaudit" => QualityAuditCommand.Run(rest),
        "facedifficult" => FaceDifficultCommand.Run(rest),
        "facebench" => FaceEvalCommand.Bench(rest),
        "modes" => PerfCommand.Modes(rest),
        "cancel" => PerfCommand.Cancel(rest),
        "realscan" => RealScanCommand.Run(rest),
        "rescan" => RescanCommand.Run(rest),
        "synth" => SynthSources.Run(rest),
        "scalegen" => ScaleGen.Run(rest),
        "scalebench" => ScaleBench.Run(rest),
        "peoplebench" => PeopleBench.Run(rest),
        "budget" => Cli.BudgetReport(rest),
        "benchgen" => StageBench.Gen(rest),
        "stagebench" => StageBench.Run(rest),
        "readsim" => ReadSim.Run(rest),
        "iomicro" => IoMicro.Run(rest),
        _ => Cli.Fail("unknown command " + args[0]),
    };
}
catch (Exception e)
{
    Console.Error.WriteLine("FAILED: " + e);
    return 2;
}

