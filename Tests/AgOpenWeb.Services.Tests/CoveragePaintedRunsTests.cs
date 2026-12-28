// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Coverage;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The seed a connecting screen gets as runs (fork only, 18 Dec 2026). A job of 40 ha at 0.25 m is 6.3 million
/// painted display cells, and as one record of 12 bytes a cell the seed was 76 MB, over the 64 MB the web server lets
/// wait for one screen (<c>WebSocketHub.MaxQueuedBytes</c>): the screen was cut off as it connected, reconnected, and was
/// sent the same seed again (a tester's anhydrous job on a Windows PC: "another screen has control" and "no
/// connection"). A run is the cells of a row that follow each other with one colour and alpha, four ints.
/// </summary>
[TestFixture, NonParallelizable]
public class CoveragePaintedRunsTests
{
    private static CoverageMapService Painted(int passes, double passWidth, double length, double resolution = 1.0)
    {
        var store = new ConfigurationStore();
        ConfigurationStore.SetInstance(store);
        store.Display.DisplayResolutionMultiplier = resolution;
        var svc = new CoverageMapService(store);
        svc.SetFieldBoundsFromPosition(0, 0);
        for (int k = 0; k < passes; k++)
        {
            double e = -passes * passWidth / 2 + k * passWidth;
            svc.StartMapping(0, new Vec2(e, -length / 2), new Vec2(e + passWidth, -length / 2));
            for (double y = -length / 2 + 1; y <= length / 2; y += 1)
                svc.AddCoveragePoint(0, new Vec2(e, y), new Vec2(e + passWidth, y));
            svc.StopMapping(0);
        }
        return svc;
    }

    private static Dictionary<(int, int), int> Expand(IEnumerable<int[]> chunks)
    {
        var cells = new Dictionary<(int, int), int>();
        foreach (var c in chunks)
        {
            Assert.That(c.Length % 4, Is.Zero, "four ints a run");
            for (int i = 0; i < c.Length; i += 4)
            {
                Assert.That(c[i + 2], Is.GreaterThan(0), "a run has cells");
                for (int k = 0; k < c[i + 2]; k++)
                    Assert.That(cells.TryAdd((c[i] + k, c[i + 1]), c[i + 3]), "no cell twice");
            }
        }
        return cells;
    }

    [Test]
    public void The_runs_are_exactly_the_painted_cells_with_their_colour_and_alpha()
    {
        // 0.25 m display cells over 0.1 m detection cells: the edge cells are partly painted (alpha under 255)
        var svc = Painted(4, 6.03, 60, 2.5);
        svc.StartMapping(1, new Vec2(40, -20), new Vec2(43.37, -20));
        for (double y = -19; y <= 20; y += 1) svc.AddCoveragePoint(1, new Vec2(40, y), new Vec2(43.37, y));
        svc.StopMapping(1);

        var cells = svc.GetPaintedDisplayCells();
        var runs = Expand(svc.GetPaintedDisplayRuns());

        Assert.That(cells.Count, Is.GreaterThan(1000));
        Assert.That(runs.Count, Is.EqualTo(cells.Count));
        foreach (var (x, y, color, alpha) in cells)
        {
            int want = (alpha << 24) | (color.R << 16) | (color.G << 8) | color.B;
            Assert.That(runs.TryGetValue((x, y), out int got), $"cell {x},{y} is in the runs");
            Assert.That(got, Is.EqualTo(want), $"cell {x},{y}");
        }
        Assert.That(cells.Any(c => c.Alpha < 255), "the test has edge cells of less than whole alpha");
    }

    [Test]
    public void The_runs_come_in_chunks_that_hold_whole_runs_and_never_more_than_asked()
    {
        var svc = Painted(6, 6, 80);
        var whole = svc.GetPaintedDisplayRuns(100_000);
        int total = whole.Sum(c => c.Length / 4);
        Assert.That(whole, Has.Count.EqualTo(1));
        Assert.That(total, Is.GreaterThan(50));

        var chunks = svc.GetPaintedDisplayRuns(7);
        Assert.That(chunks.Count, Is.EqualTo((total + 6) / 7));
        Assert.That(chunks.All(c => c.Length <= 7 * 4 && c.Length > 0));
        Assert.That(chunks.Sum(c => c.Length / 4), Is.EqualTo(total));
        // Compared cell by cell through the dictionaries: NUnit's EquivalentTo is quadratic, and with the
        // hundreds of thousands of cells these runs hold it never finished (the CI test job ran for 6 hours).
        var inChunks = Expand(chunks);
        var inWhole = Expand(whole);
        Assert.That(inChunks.Count, Is.EqualTo(inWhole.Count));
        Assert.That(inWhole.All(kv => inChunks.TryGetValue(kv.Key, out var v) && v == kv.Value), "the same cells, the same colours");
    }

    [Test]
    public void Nothing_painted_gives_no_chunks()
    {
        var store = new ConfigurationStore();
        ConfigurationStore.SetInstance(store);
        var svc = new CoverageMapService(store);
        svc.SetFieldBoundsFromPosition(0, 0);
        Assert.That(svc.GetPaintedDisplayRuns(), Is.Empty);
    }

    [Test]
    public void A_job_of_the_size_that_cut_the_screen_off_goes_as_a_small_fraction_of_what_the_web_server_lets_wait()
    {
        // 44 passes of 6 m, 240 m long: some 6.3 million display cells at 0.1 m, 76 MB as cells.
        var svc = Painted(44, 6, 240);
        var chunks = svc.GetPaintedDisplayRuns();
        long cells = 0, runs = 0, bytes = 0;
        foreach (var c in chunks)
        {
            runs += c.Length / 4;
            bytes += 5 + c.Length * 4L;
            for (int i = 2; i < c.Length; i += 4) cells += c[i];
        }
        TestContext.Out.WriteLine($"{cells:N0} cells as {runs:N0} runs: {bytes / 1024:N0} KB in {chunks.Count} frames (as cells: {cells * 12 / 1024:N0} KB)");
        const long hubLimit = 64L * 1024 * 1024; // WebSocketHub.MaxQueuedBytes
        Assert.That(cells * 12, Is.GreaterThan(hubLimit), "the job is one the cells' seed cut the screen off at");
        Assert.That(bytes, Is.LessThan(hubLimit / 20), "as runs it is a few MB");
        Assert.That(chunks.All(c => c.Length * 4L < hubLimit / 8), "every frame is small");
    }

    [Test]
    public void A_job_worked_along_curves_gives_the_same_ground_and_stays_small()
    {
        // Curved passes (a field of AB curves, not AB lines): half circles round one point, 6 m wide, 12 m apart.
        // The cells of a row then run at a slant, so each pass is a short run in every row: the least a run can save.
        var store = new ConfigurationStore();
        ConfigurationStore.SetInstance(store);
        store.Display.DisplayResolutionMultiplier = 1.0;
        var svc = new CoverageMapService(store);
        svc.SetFieldBoundsFromPosition(0, 0);
        for (int k = 0; k < 14; k++)
        {
            double r = 60 + k * 12;
            svc.StartMapping(0, new Vec2(r, 0), new Vec2(r + 6, 0));
            for (double a = 0.002; a <= Math.PI; a += 0.5 / r)
                svc.AddCoveragePoint(0, new Vec2(r * Math.Cos(a), r * Math.Sin(a)), new Vec2((r + 6) * Math.Cos(a), (r + 6) * Math.Sin(a)));
            svc.StopMapping(0);
        }
        var cells = svc.GetPaintedDisplayCells();
        var chunks = svc.GetPaintedDisplayRuns(1000);
        var runs = Expand(chunks);
        Assert.That(cells.Count, Is.GreaterThan(100_000));
        Assert.That(runs.Count, Is.EqualTo(cells.Count));
        foreach (var (x, y, color, alpha) in cells)
            Assert.That(runs[(x, y)], Is.EqualTo((alpha << 24) | (color.R << 16) | (color.G << 8) | color.B), $"cell {x},{y}");
        long bytes = chunks.Sum(c => 5 + c.Length * 4L);
        TestContext.Out.WriteLine($"{cells.Count:N0} cells as {chunks.Sum(c => c.Length / 4):N0} runs: {bytes / 1024:N0} KB (as cells {cells.Count * 12L / 1024:N0} KB)");
        Assert.That(bytes, Is.LessThan(cells.Count * 12L), "even along curves a run is fewer bytes than its cells");
    }
}
