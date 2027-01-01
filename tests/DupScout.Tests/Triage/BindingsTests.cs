using DupScout.Core.Triage;

namespace DupScout.Tests.Triage;

public class BindingsTests : IDisposable
{
    private readonly TriageKit _k = new();
    public void Dispose() => _k.Dispose();

    [Fact]
    public void The_defaults_have_no_conflicts_and_destinations_get_the_digits()
    {
        var c = _k.Config("A", "B", "C");
        Assert.Equal(new[] { "D1", "D2", "D3" }, c.Destinations.Select(d => d.Key));
        Assert.Empty(Bindings.Conflicts(c));
        Assert.Equal("B", Bindings.Resolve(c, "D2").Destination!.Name);
        Assert.Equal("Skip", Bindings.Resolve(c, "Space").Command);
        Assert.Equal("Undo", Bindings.Resolve(c, "Ctrl+Z").Command);
        Assert.Equal((null, null), Bindings.Resolve(c, "D9"));
    }

    [Theory]
    [InlineData("NumPad1", false, "D1")]
    [InlineData("Add", false, "OemPlus")]
    [InlineData("Z", true, "Ctrl+Z")]
    public void Keys_are_normalised(string key, bool ctrl, string expected) => Assert.Equal(expected, Bindings.Normalize(key, ctrl));

    [Fact]
    public void Custom_keys_and_mouse_buttons_resolve_and_disabled_destinations_do_not()
    {
        var c = _k.Config("A", "B");
        c.Destinations[0].Key = "Q"; c.Destinations[0].Mouse = "XButton1"; c.Keys["Skip"] = "Middle"; c.Destinations[1].Enabled = false;
        Assert.Equal("A", Bindings.Resolve(c, "Q").Destination!.Name);
        Assert.Equal("A", Bindings.Resolve(c, "XButton1").Destination!.Name);
        Assert.Equal("Skip", Bindings.Resolve(c, "Middle").Command);
        Assert.Null(Bindings.Resolve(c, "D2").Destination);
        Assert.Null(Bindings.Resolve(c, "Space").Command);
    }

    [Fact]
    public void Conflicts_and_reserved_keys_are_reported()
    {
        var c = _k.Config("A", "B");
        c.Destinations[1].Key = "D1"; c.Destinations[0].Mouse = "Middle"; c.Keys["Undo"] = "Middle";
        var problems = Bindings.Conflicts(c);
        Assert.Contains(problems, p => p.StartsWith("1 is assigned to"));
        Assert.Contains(problems, p => p.Contains("Middle click is assigned to"));
        c = _k.Config("A"); c.Destinations[0].Key = "Ctrl+D1";
        Assert.Contains("used by DupScout", Assert.Single(Bindings.Conflicts(c)));
        Assert.NotNull(Bindings.Refusal("Alt+F4"));
        Assert.NotNull(Bindings.Refusal("Tab"));
        Assert.Null(Bindings.Refusal("Ctrl+Shift+M"));
    }

    [Fact]
    public void Restore_defaults_puts_the_digits_back_and_clears_custom_commands()
    {
        var c = _k.Config("A", "B");
        c.Destinations[0].Key = "Q"; c.Destinations[1].Mouse = "XButton2"; c.Keys["Skip"] = "X";
        Bindings.RestoreDefaults(c);
        Assert.Equal(new[] { "D1", "D2" }, c.Destinations.Select(d => d.Key));
        Assert.All(c.Destinations, d => Assert.Equal("", d.Mouse));
        Assert.Equal("Space", Bindings.CommandGesture(c, "Skip"));
    }

    [Fact]
    public void Settings_survive_a_reopen_of_the_database()
    {
        var c = _k.Config("A"); c.Destinations[0].Color = "#FF0000"; c.Keys["Skip"] = "X"; c.Conflict = ConflictPolicy.Ask; c.Recursive = true;
        _k.Store.SaveConfig(c);
        var again = new TriageStore(new DupScout.Core.Storage.Database(_k.Env.Db.Path)).LoadConfig();
        Assert.Equal(("#FF0000", "X", ConflictPolicy.Ask, true), (again.Destinations[0].Color, again.Keys["Skip"], again.Conflict, again.Recursive));
    }

    [Fact]
    public void Validation_names_every_reason_a_session_cannot_start()
    {
        var source = _k.Source;
        var c = _k.Config(source, @"C:\Windows\System32");
        var problems = TriageSession.Validate(_k.Env.Quarantine, source, c);
        Assert.Contains(problems, p => p.Contains("source folder itself"));
        Assert.Contains(problems, p => p.Contains("System32"));
        Assert.Single(TriageSession.Validate(_k.Env.Quarantine, Path.Combine(source, "nope"), c));
        Assert.Contains("Add at least one destination.", TriageSession.Validate(_k.Env.Quarantine, source, new TriageConfig()));
        Assert.Empty(TriageSession.Validate(_k.Env.Quarantine, source, _k.Config("A")));
    }
}
