namespace DupScout.Accuracy;

public static class Cli
{
    public const string Usage = @"DupScout.Accuracy - ground-truth dataset generator and accuracy harness for reference search

  generate [--category images|videos|audio|documents|other|fixtures|all] [--max-gb N] [--root dir] [--seed N]
           [--refs N] [--large-mb N] [--many N] [--manifests-only]
  evaluate [--category images|videos|audio|documents|other|fixtures|mixed|all] [--reference id] [--cpu-only]
           [--report-dir dir] [--root dir] [--limit N] [--fake sha256]
           [--checkpoint-dir dir] [--resume] [--perf-mode balanced|powersaver] [--min-free-mb N]
  realscan --folder dir --db dir [--cancel-in step-title --cancel-delay-ms N] [--gpu]   scan a real folder, log step progress
  rescan   --folder dir [--work scratch-dir --mutate N] [--db dir]   pair-verdict cache: cold vs warm scan, identical-groups check (generated data only)
  perf     [--root dir] [--report-dir dir] [--warm] [--max-seconds N]
  synth    --out dir                 tiny synthetic sources for development (no downloads needed)
  budget   [--root dir]              size report of the test-data tree

  Test-data root defaults to $DUPSCOUT_TESTDATA or C:\dev\dupscout-testdata.";

    public static int Fail(string msg) { Console.Error.WriteLine(msg); Console.Error.WriteLine(Usage); return 1; }

    public static string? Opt(string[] a, string name) { for (int i = 0; i < a.Length - 1; i++) if (a[i] == name) return a[i + 1]; return null; }
    public static bool Flag(string[] a, string name) => a.Contains(name);
    public static DataRoot Root(string[] a) => new(Opt(a, "--root"));

    public static int BudgetReport(string[] a)
    {
        var r = Root(a);
        Console.WriteLine(new Budget(r, 4.5).Report());
        return 0;
    }
}
