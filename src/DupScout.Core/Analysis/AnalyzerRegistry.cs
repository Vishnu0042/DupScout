namespace DupScout.Core.Analysis;

/// <summary>Finds every concrete IContentAnalyzer in this assembly (parameterless ctor). Adding an analyzer = adding a class.</summary>
public static class AnalyzerRegistry
{
    public static IReadOnlyList<IContentAnalyzer> Discover() =>
        typeof(IContentAnalyzer).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IContentAnalyzer).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
            .OrderBy(t => t.Name)
            .Select(t => (IContentAnalyzer)Activator.CreateInstance(t)!)
            .ToList();
}
