// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>The page's own files read from the source, and its scripts run in node for a test.</summary>
internal static class PageInNode
{
    public static string Read(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null);
        return File.ReadAllText(Path.Combine(new[] { dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot" }.Concat(parts).ToArray()));
    }

    public static string Run(string script)
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(file, script);
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(file);
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            using (p)
            {
                var error = p.StandardError.ReadToEndAsync();
                string output = p.StandardOutput.ReadToEnd();
                Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
                Assert.That(p.ExitCode, Is.Zero, error.Result);
                return output.Replace("\r\n", "\n").TrimEnd('\n');
            }
        }
        finally { File.Delete(file); }
    }
}
