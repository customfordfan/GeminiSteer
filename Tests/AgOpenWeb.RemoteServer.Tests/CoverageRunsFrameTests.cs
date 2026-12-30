// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The painted ground a connecting screen is seeded with, as runs (fork only, 18 Dec 2026): as one record of 12 bytes
/// a cell a job of 40 ha was a 76 MB frame, more than the web server lets wait for one screen, and the screen was cut
/// off as it connected, again and again. The frame is <see cref="WireCodec.EncodeCoverageRuns"/>, read by
/// <c>transport.js</c> and drawn by <c>drawCoverageSk</c> (both run in node), a run as one rectangle on the GPU
/// target and on the 2D fallback, the same pixels as the cells it stands for.
/// </summary>
[TestFixture]
public class CoverageRunsFrameTests
{
    [Test]
    public void The_frame_is_a_type_a_count_and_the_ints()
    {
        var runs = new[] { 3, 4, 5, unchecked((int)0xFF102030), 0, 1, 2, unchecked((int)0x80FFFFFF) };
        var f = WireCodec.EncodeCoverageRuns(new CoverageRunsDto(runs));
        Assert.That(f[0], Is.EqualTo(30).And.EqualTo(WireCodec.CoverageRuns));
        Assert.That(BitConverter.ToInt32(f, 1), Is.EqualTo(8));
        Assert.That(f.Length, Is.EqualTo(5 + 8 * 4));
        for (int i = 0; i < runs.Length; i++)
            Assert.That(BitConverter.ToInt32(f, 5 + i * 4), Is.EqualTo(runs[i]));
    }

    [Test]
    public void The_page_reads_the_frame_into_whole_runs()
    {
        var f = Convert.ToBase64String(WireCodec.EncodeCoverageRuns(new CoverageRunsDto(
            new[] { 3, 4, 5, unchecked((int)0xFF102030), 0, 1, 2, unchecked((int)0x80FFFFFF) })));
        var got = ReadWithTransport($"deliver(sockets[0], '{f}');");
        Assert.That(got, Is.EqualTo("3,4,5,-15720400,0,1,2,-2130706433"));
    }

    [Test]
    public void The_page_draws_a_run_as_the_cells_it_stands_for_on_the_gpu_target_and_on_the_2d_canvas()
    {
        // Cells and the same ground as runs, drawn through the page's own drawCoverageSk: the same pixels.
        const string body = """
            const cellsBatch = [0,0,A, 1,0,A, 2,0,A, 3,0,B, 0,1,A, 1,1,A, 5,1,A];
            const runsBatch  = [0,0,3,A, 3,0,1,B, 0,1,2,A, 5,1,1,A];
            for (const mode of ['gpu', '2d']) {
              const asCells = pixels(mode, { cells: Int32Array.from(cellsBatch) });
              const asRuns = pixels(mode, { runs: Int32Array.from(runsBatch) });
              out(mode + ':' + (asCells === asRuns && asCells.length > 0 ? 'same' : 'DIFFERENT ' + asCells + ' / ' + asRuns) + ' ');
            }
            """;
        Assert.That(RunPage(body), Is.EqualTo("gpu:same 2d:same "));
    }

    [Test]
    public void A_run_batch_larger_than_a_frames_budget_is_drawn_over_the_frames_in_order()
    {
        const string body = """
            COV_DRAIN_BUDGET = 3;
            const runs = []; for (let y = 0; y < 5; y++) runs.push(0, y, 4, A); // five runs
            const gpu = frames('gpu', { runs: Int32Array.from(runs) });
            const flat = frames('2d', { runs: Int32Array.from(runs) });
            out(gpu.join('|') + ' ' + flat.join('|'));
            """;
        // the budget counts runs: 3 runs (12 cells) in the first frame, the last 2 (8 cells) in the second
        Assert.That(RunPage(body), Is.EqualTo("12|8 12|8"));
    }

    private static string ReadWithTransport(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const timers = [], sockets = [];
            const listen = { addEventListener() {} };
            globalThis.window = listen;
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() {} };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = f => { timers.push(f); return 0; };
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send() {}
              close() {}
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine("""
            const out = v => process.stdout.write(String(v));
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({ onCoverageRuns: m => out(Array.from(m.runs).join(',')) }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            """);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    // drawCoverageSk as written in js/map-layers.js on a stand-in of CanvasKit and the canvas that records each rectangle.
    private static string RunPage(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "map-layers.js"));
        var draw = Regex.Match(js, @"\nfunction drawCoverageSk\(canvas\) \{.*?\n\}\n", RegexOptions.Singleline);
        Assert.That(draw.Success, "drawCoverageSk in js/map-layers.js");
        var script = new StringBuilder("""
            const RENDER_DELAY = 130, COV_REBUILD_MS = 0;
            let COV_DRAIN_BUDGET = 40000;
            let covCells = 0, covEdgeRgb = 0, covEdgeWork = null;
            const A = 0xFF336699 | 0, B = 0x80CC8844 | 0;
            const CK = { Color: (r, g, b, a) => [r, g, b, a].join('/'), XYWHRect: (x, y, w, h) => [x, y, w, h],
                         MakeImageFromCanvasImageSource: () => ({ delete() {} }), FilterMode: {}, MipmapMode: {} };
            function drawCoverageWorkSk() { return true; }
            function clipOutsideCoverageEdges() {}
            const stubCanvas = { getSaveCount: () => 0, restoreToCount() {} };
            const H = 10;
            let rects = [];
            function makeCov(mode, batch) {
              rects = [];
              const cov = { cellSize: 1, originE: 0, originN: 0, width: 10, height: H, dirty: false, lastBuild: 0, skImg: null,
                            pending: [{ ...batch, t: -1e9 }] };
              if (mode === 'gpu') {
                const paint = { color: '', setColor(c) { this.color = c; }, delete() {} };
                const sk = { drawRect(r) { rects.push([r[0], r[1], r[2], r[3], paint.color].join(',')); } };
                cov.covPaint = paint;
                cov.surface = { getCanvas: () => sk, flush() {}, makeImageSnapshot: () => ({ delete() {} }) };
              } else {
                let fill = '';
                cov.cctx = { set fillStyle(v) { fill = v; }, clearRect() {}, fillRect(x, y, w, h) { rects.push([x, y, w, h, fill].join(',')); } };
                cov.canvas = {};
              }
              return cov;
            }
            // the cells a batch painted, each one as 'x,y,colour' in a sorted list
            function pixelsOf() {
              const px = [];
              for (const r of rects) { const [x, y, w, h, c] = r.split(',').slice(0, 4).map(Number).concat(r.split(',').slice(4).join(','));
                for (let i = 0; i < w; i++) px.push(x + i + ',' + y + ',' + c); }
              return px.sort().join(';');
            }
            function pixels(mode, batch) { cov = makeCov(mode, batch); drawCoverageSk(stubCanvas); return pixelsOf(); }
            // the cells drawn in each frame, until the batch is all drawn
            function frames(mode, batch) {
              cov = makeCov(mode, batch); const per = [];
              for (let f = 0; f < 10 && cov.pending.length; f++) { rects = []; drawCoverageSk(stubCanvas); per.push(rects.reduce((n, r) => n + Number(r.split(',')[2]), 0)); }
              return per;
            }
            let cov = null;
            const out = v => process.stdout.write(String(v));

            """);
        script.AppendLine(draw.Value);
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-covruns-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script);
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.ArgumentList.Add(path);
            Process p;
            try { p = Process.Start(start)!; }
            catch (System.ComponentModel.Win32Exception) { Assert.Ignore("node is not installed"); throw; }
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEnd();
            Assert.That(p.WaitForExit(30_000), Is.True, "node did not finish");
            Assert.That(p.ExitCode, Is.Zero, stderr);
            return stdout.Result;
        }
        finally { File.Delete(path); }
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
