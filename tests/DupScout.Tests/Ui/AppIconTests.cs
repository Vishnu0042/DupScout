namespace DupScout.Tests.Ui;

/// <summary>5.2: the application icon is wired into the exe, the sidebar and the installer, and the .ico holds every size Windows asks for in a format all of Windows reads.</summary>
public class AppIconTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent;
        return d!.FullName;
    }

    [Fact]
    public void The_icon_is_referenced_by_the_exe_the_sidebar_and_the_installer()
    {
        var root = Root();
        Assert.Contains(@"<ApplicationIcon>Assets\DupScout.ico</ApplicationIcon>", File.ReadAllText(Path.Combine(root, "src", "DupScout.App", "DupScout.App.csproj")));
        Assert.Contains("/Assets/DupScout-64.png", File.ReadAllText(Path.Combine(root, "src", "DupScout.App", "MainWindow.xaml")));
        Assert.Contains(@"SetupIconFile=..\src\DupScout.App\Assets\DupScout.ico", File.ReadAllText(Path.Combine(root, "installer", "DupScout.iss")));
    }

    [Fact]
    public void The_ico_holds_16_to_256_pixels_bitmaps_below_256_and_png_at_256()
    {
        var b = File.ReadAllBytes(Path.Combine(Root(), "src", "DupScout.App", "Assets", "DupScout.ico"));
        Assert.Equal(0, BitConverter.ToUInt16(b, 0)); Assert.Equal(1, BitConverter.ToUInt16(b, 2));
        int n = BitConverter.ToUInt16(b, 4); var sizes = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int e = 6 + 16 * i, size = b[e] == 0 ? 256 : b[e]; sizes.Add(size);
            int off = BitConverter.ToInt32(b, e + 12);
            bool png = b[off] == 0x89 && b[off + 1] == (byte)'P';
            Assert.Equal(size == 256, png);                                   // small PNG entries are not read by every Windows component
            if (!png) Assert.Equal(40, BitConverter.ToInt32(b, off));           // BITMAPINFOHEADER
        }
        Assert.Equal(new[] { 16, 20, 24, 32, 40, 48, 64, 128, 256 }, sizes);
    }
}
