// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using JustZip.Core.Extraction;
using Xunit;

namespace JustZip.Core.Tests.Extraction;

public sealed class LongPathReparseTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void DetectsJunction_AtShortAndLongPaths(int padding)
    {
        string root = Path.Combine(Path.GetTempPath(), "jz-long-" + Guid.NewGuid().ToString("N"));
        string deep = root;
        for (int i = 0; i < padding; i++)
            deep = Path.Combine(deep, new string('a', 50));
        string target = Path.Combine(root, "target");
        string junction = Path.Combine(deep, "link");
        try
        {
            Directory.CreateDirectory(deep);
            Directory.CreateDirectory(target);
            using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"\\\\?\\{junction}\" \"{target}\"")
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!)
            {
                mklink.WaitForExit();
            }
            Assert.True(Directory.Exists(junction), "无法创建测试用目录联接");

            Assert.True(SafePathResolver.HasReparsePointInPath(root, Path.Combine(junction, "file.txt")));
            Assert.False(SafePathResolver.HasReparsePointInPath(root, Path.Combine(deep, "file.txt")));
        }
        finally
        {
            if (Directory.Exists(junction))
                Directory.Delete(junction);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
