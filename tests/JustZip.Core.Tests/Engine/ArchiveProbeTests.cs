// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text;
using JustZip.Core.Engine;
using Xunit;

namespace JustZip.Core.Tests.Engine;

/// <summary>ArchiveProbe：不需要 7z.dll。</summary>
public sealed class ArchiveProbeTests : IDisposable
{
    private readonly string _tempDir;

    public ArchiveProbeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustZip_ProbeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Probe_Zip_ReportsHeadAndCandidates()
    {
        string path = Path.Combine(_tempDir, "probe.zip");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            ZipArchiveEntry entry = zip.CreateEntry("a.txt");
            using Stream s = entry.Open();
            s.Write("hello"u8);
        }

        ProbeReport report = ArchiveProbe.Probe(path);

        Assert.Equal(ArchiveKind.Zip, report.HeadKind);
        Assert.NotEmpty(report.Candidates);
        Assert.Contains(report.Candidates, c => c.Kind == ArchiveKind.Zip && c.Offset == 0);
        Assert.NotNull(report.ZipInfo);
        Assert.Equal(1, report.ZipInfo!.EntryCount);
    }

    [Fact]
    public void Probe_NoDeepScan_StillFindsHeadCandidate()
    {
        string path = Path.Combine(_tempDir, "nodeep.zip");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            zip.CreateEntry("a.txt");
        }

        var options = new OpenOptions
        {
            PolyglotScan = true,
            ScanOptions = new PolyglotScanOptions { DeepScan = false },
        };

        ProbeReport report = ArchiveProbe.Probe(path, options);

        Assert.Equal(ArchiveKind.Zip, report.HeadKind);
        Assert.NotEmpty(report.Candidates);
    }
}
