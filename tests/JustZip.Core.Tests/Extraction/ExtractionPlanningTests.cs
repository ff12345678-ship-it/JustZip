// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using JustZip.Core.Extraction;
using Xunit;

namespace JustZip.Core.Tests.Extraction;

public sealed class ExtractionPlanningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "justzip-test-" + Guid.NewGuid().ToString("N"));

    public ExtractionPlanningTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Arc(string name = "pack.zip") => Path.Combine(_dir, name);

    [Fact]
    public void SingleFile_ExtractsHere()
    {
        var plan = SmartExtractPlanner.Plan(Arc(), ["readme.txt"], _dir);
        Assert.Equal(_dir, plan.TargetDirectory);
        Assert.False(plan.CreatedFolder);
        Assert.Null(plan.RootRenameFrom);
    }

    [Fact]
    public void SingleFolder_ExtractsHere()
    {
        var plan = SmartExtractPlanner.Plan(Arc(), ["game/", "game/a.exe", "Game\\data\\b.dat", "./game/c.txt"], _dir);
        Assert.False(plan.CreatedFolder);
        Assert.Equal(_dir, plan.TargetDirectory);
    }

    [Fact]
    public void MultiRoot_CreatesFolder()
    {
        var plan = SmartExtractPlanner.Plan(Arc("my pack.zip"), ["a.txt", "b/c.txt"], _dir);
        Assert.True(plan.CreatedFolder);
        Assert.Equal(Path.Combine(_dir, "my pack"), plan.TargetDirectory);
    }

    [Fact]
    public void MacJunk_IsIgnored()
    {
        var plan = SmartExtractPlanner.Plan(Arc(),
            ["photos/1.jpg", "__MACOSX/photos/._1.jpg", ".DS_Store", "photos/.DS_Store"], _dir);
        Assert.False(plan.CreatedFolder);
    }

    [Fact]
    public void EmptyArchive_CreatesFolder()
    {
        var plan = SmartExtractPlanner.Plan(Arc(), [], _dir);
        Assert.True(plan.CreatedFolder);
    }

    [Fact]
    public void SingleRootConflict_IsRenamed()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "game"));
        var plan = SmartExtractPlanner.Plan(Arc(), ["game/a.exe"], _dir);
        Assert.False(plan.CreatedFolder);
        Assert.Equal("game", plan.RootRenameFrom);
        Assert.Equal("game (2)", plan.RootRenameTo);

        File.WriteAllText(Path.Combine(_dir, "photo.jpg"), "x");
        plan = SmartExtractPlanner.Plan(Arc(), ["photo.jpg"], _dir);
        Assert.Equal("photo (2).jpg", plan.RootRenameTo);
    }

    [Fact]
    public void MultiRootFolderConflict_IsRenamed()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "pack"));
        var plan = SmartExtractPlanner.Plan(Arc(), ["a", "b"], _dir);
        Assert.Equal(Path.Combine(_dir, "pack (2)"), plan.TargetDirectory);
    }

    [Fact]
    public void Modes_AreRespected()
    {
        var always = SmartExtractPlanner.Plan(Arc(), ["a.txt"], _dir, new SmartExtractOptions { Mode = SmartExtractMode.AlwaysCreateFolder });
        Assert.True(always.CreatedFolder);
        var never = SmartExtractPlanner.Plan(Arc(), ["a.txt", "b.txt"], _dir, new SmartExtractOptions { Mode = SmartExtractMode.NeverCreateFolder });
        Assert.False(never.CreatedFolder);
    }

    [Theory]
    [InlineData("a.zip", "a")]
    [InlineData("a.tar.gz", "a")]
    [InlineData("a.TGZ", "a")]
    [InlineData("a.tar.bz2", "a")]
    [InlineData("a.tbz2", "a")]
    [InlineData("a.tar.xz", "a")]
    [InlineData("a.txz", "a")]
    [InlineData("a.tar.zst", "a")]
    [InlineData("a.tzst", "a")]
    [InlineData("movie.part1.rar", "movie")]
    [InlineData("movie.part01.rar", "movie")]
    [InlineData("a.7z.001", "a")]
    [InlineData("a.zip.001", "a")]
    [InlineData("a.z01", "a")]
    [InlineData("v1.2.0.zip", "v1.2.0")]
    [InlineData("...zip", "archive")]
    public void BaseName(string file, string expected)
        => Assert.Equal(expected, SmartExtractPlanner.GetArchiveBaseName(Path.Combine("C:\\x", file)));

    [Fact]
    public void BaseName_Polyglot() => Assert.Equal("movie", SmartExtractPlanner.GetArchiveBaseName("C:\\x\\movie.mp4", isPolyglot: true));

    [Theory]
    [InlineData("../evil.txt", null)]
    [InlineData("a/../../b", null)]
    [InlineData("a/.. /b", null)]
    [InlineData("C:\\Windows\\x", "Windows\\x")]
    [InlineData("/etc/passwd", "etc\\passwd")]
    [InlineData("\\\\server\\share\\f", "server\\share\\f")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("dir/LPT1", "dir\\_LPT1")]
    [InlineData("COM¹.txt", "_COM¹.txt")]
    [InlineData("dir/LPT²", "dir\\_LPT²")]
    [InlineData("a:b.txt", "a_b.txt")]
    [InlineData("file.txt:hidden", "file.txt_hidden")]
    [InlineData("dir./x. ", "dir\\x")]
    [InlineData("a//./b", "a\\b")]
    [InlineData("q?*<>|\".txt", "q______.txt")]
    [InlineData("", null)]
    [InlineData("./", null)]
    [InlineData("中文/日本語.txt", "中文\\日本語.txt")]
    public void Sanitize(string input, string? expected) => Assert.Equal(expected, SafePathResolver.Sanitize(input));

    [Fact]
    public void ResolveUnder_BlocksEscape()
    {
        Assert.Equal(Path.Combine(_dir, "a", "b.txt"), SafePathResolver.ResolveUnder(_dir, "a\\b.txt"));
        Assert.Null(SafePathResolver.ResolveUnder(_dir, "..\\x.txt"));
        Assert.Null(SafePathResolver.ResolveUnder(_dir, "C:\\x.txt"));
        Assert.Null(SafePathResolver.ResolveUnder(_dir + "\\sub", "..\\sub2\\x"));
    }

    [Fact]
    public void ConflictResolver_Variants()
    {
        string f = Path.Combine(_dir, "a.txt");
        Assert.Equal(f, ConflictResolver.GetUniquePath(f));
        File.WriteAllText(f, "");
        Assert.Equal(Path.Combine(_dir, "a (2).txt"), ConflictResolver.GetUniquePath(f));
        File.WriteAllText(Path.Combine(_dir, "a (2).txt"), "");
        Assert.Equal(Path.Combine(_dir, "a (3).txt"), ConflictResolver.GetUniquePath(f));

        string d = Path.Combine(_dir, "folder.v2");
        Directory.CreateDirectory(d);
        Assert.Equal(Path.Combine(_dir, "folder.v2 (2)"), ConflictResolver.GetUniquePath(d));

        string dot = Path.Combine(_dir, ".gitignore");
        File.WriteAllText(dot, "");
        Assert.Equal(Path.Combine(_dir, ".gitignore (2)"), ConflictResolver.GetUniquePath(dot));
    }

    [Fact]
    public void MarkOfTheWeb_RoundTrip()
    {
        string f = Path.Combine(_dir, "m.zip");
        File.WriteAllText(f, "x");
        Assert.Null(MarkOfTheWeb.ReadZoneIdentifier(f));
        MarkOfTheWeb.Write(f, "[ZoneTransfer]\r\nZoneId=3\r\n");
        Assert.Contains("ZoneId=3", MarkOfTheWeb.ReadZoneIdentifier(f));
        MarkOfTheWeb.Write(f, "[ZoneTransfer]\r\nZoneId=1\r\n");
        Assert.Null(MarkOfTheWeb.ReadZoneIdentifier(f));
    }

    [Fact]
    public void HasReparsePointInPath_DetectsJunction()
    {
        string root = Path.Combine(_dir, "extract_root");
        string realSub = Path.Combine(root, "real");
        string outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(realSub);
        Directory.CreateDirectory(outside);

        Assert.False(SafePathResolver.HasReparsePointInPath(root, Path.Combine(realSub, "a.txt")));

        string junction = Path.Combine(root, "link_dir");
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outside}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit();
        Assert.Equal(0, proc.ExitCode);

        Assert.True(SafePathResolver.HasReparsePointInPath(root, junction));
        Assert.True(SafePathResolver.HasReparsePointInPath(root, Path.Combine(junction, "evil.txt")));
    }
}
