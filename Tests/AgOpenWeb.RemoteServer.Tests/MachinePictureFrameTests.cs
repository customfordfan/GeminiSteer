// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Models.MachinePictures;
using AgOpenWeb.Services.MachinePictures;
using NSubstitute;
using NUnit.Framework;
using SkiaSharp;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// Machine pictures users imported (fork only, Docs/MACHINE_PICTURES.md): the picture written again by SkiaSharp with
/// its pixels only; the routes that import one (the screen in control only, with Fork Extras › Map drawings on) and
/// give its picture and its .zip; the packs and each profile's choice at the end of the Config frame, read by
/// <c>transport.js</c> only when the frame has them; and the page's notes and list (<c>js/machine-pictures.js</c> run in
/// node), the pack's name and author shown as text.
/// </summary>
[TestFixture]
public class MachinePictureFrameTests
{
    /// <summary>The Config frame's tail with no pack and none chosen: two empty texts and a count of 0.</summary>
    public const int EmptyTail = 4 + 4 + 4;

    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "aow-mp-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    // ---- Pictures and packs ----

    /// <summary>A real PNG: a red box on a transparent ground.</summary>
    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = new SKColor(200, 20, 30, 255) })
            canvas.DrawRect(width / 4f, height / 4f, width / 2f, height / 2f, paint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private const string TractorJson = """
        { "format": "agopenweb-machine-picture", "version": 1, "name": "Red <b>tractor</b>", "author": "example-farmer",
          "licence": "CC BY 4.0", "kind": "tractor", "pixelsPerMetre": 50, "rearAxle": [100, 300], "frontAxle": [100, 165] }
        """;

    private const string DrillJson = """
        { "format": "agopenweb-machine-picture", "version": 1, "name": "Seed drill", "author": "example-farmer",
          "licence": "CC BY 4.0", "kind": "trailed", "pixelsPerMetre": 50, "hitch": [100, 10], "workLine": 290, "workWidth": 3 }
        """;

    private static byte[] Zip(string json, byte[] png)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var s = zip.CreateEntry("machine.json").Open()) s.Write(Encoding.UTF8.GetBytes(json));
            using (var s = zip.CreateEntry("picture.png").Open()) s.Write(png);
        }
        return ms.ToArray();
    }

    private MachinePictureService Service()
    {
        var service = new MachinePictureService(new SkiaPictureRecoder(), null, _folder);
        service.Start();
        return service;
    }

    /// <summary>A PNG with a text chunk put in after its IHDR (the CRC worked out), as an editor may write one.</summary>
    private static byte[] WithTextChunk(byte[] png, string text)
    {
        byte[] type = "tEXt"u8.ToArray(), data = Encoding.Latin1.GetBytes("Comment\0" + text);
        var chunk = new List<byte>();
        chunk.AddRange(BigEndian(data.Length));
        chunk.AddRange(type);
        chunk.AddRange(data);
        chunk.AddRange(BigEndian((int)Crc32(type.Concat(data).ToArray())));
        const int afterIhdr = 8 + 4 + 4 + 13 + 4;
        return png.Take(afterIhdr).Concat(chunk).Concat(png.Skip(afterIhdr)).ToArray();
    }

    private static byte[] BigEndian(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static uint Crc32(byte[] bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    [Test]
    public void The_picture_is_written_again_with_its_pixels_only()
    {
        var png = WithTextChunk(Png(200, 320), "written by someone, not for the app");
        Assert.That(Encoding.Latin1.GetString(png), Does.Contain("written by someone"), "the chunk is in the file given");
        var kept = new SkiaPictureRecoder().RecodePng(png, 2048, out int w, out int h, out var refusal);
        Assert.That(refusal, Is.Null);
        Assert.That((w, h), Is.EqualTo((200, 320)));
        Assert.That(Encoding.Latin1.GetString(kept!), Does.Not.Contain("written by someone"), "only the pixels are kept");

        using var before = SKBitmap.Decode(png);
        using var after = SKBitmap.Decode(kept);
        Assert.That(after.GetPixel(100, 120), Is.EqualTo(before.GetPixel(100, 120)), "the box");
        Assert.That(after.GetPixel(5, 5).Alpha, Is.Zero, "the transparent ground stays transparent");
    }

    [Test]
    public void A_picture_that_is_no_png_or_is_cut_short_is_refused()
    {
        var recoder = new SkiaPictureRecoder();
        using (var bitmap = new SKBitmap(20, 20))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 80))
        {
            Assert.That(recoder.RecodePng(jpeg.ToArray(), 2048, out _, out _, out var r1), Is.Null);
            Assert.That(r1, Is.EqualTo("picture.png is not a PNG picture the app reads."));
        }
        var png = Png(200, 320);
        Assert.That(recoder.RecodePng(png[..(png.Length / 2)], 2048, out _, out _, out var r2), Is.Null);
        Assert.That(r2, Is.Not.Null);
        Assert.That(recoder.RecodePng(png, 100, out _, out _, out var r3), Is.Null);
        Assert.That(r3, Is.EqualTo("picture.png is 200 by 320 pixels; it may have at most 100 each way."));
    }

    [Test]
    public void A_pack_with_a_real_picture_is_imported_and_read_back()
    {
        var service = Service();
        var r = service.Import(Zip(TractorJson, Png(200, 320)));
        Assert.That(r.Ok, Is.True, r.Message);
        Assert.That(r.Pack!.Info.Wheelbase, Is.EqualTo(2.7).Within(1e-9));
        using var kept = SKBitmap.Decode(service.ReadPicture(r.Pack.Id));
        Assert.That((kept.Width, kept.Height), Is.EqualTo((200, 320)));
    }

    // ---- The routes ----

    private static SimpleWebServer.PostRequest Post(Guid client, byte[] body) =>
        new(new Dictionary<string, string> { ["client"] = client.ToString() }, body);

    [Test]
    public void Only_the_screen_in_control_imports_a_pack_and_only_with_map_drawings_on()
    {
        var service = Service();
        var host = new RemoteServerHost { MachinePictures = service };
        var authority = new ControlAuthority();
        var config = new ConfigurationStore();
        Guid holder = Guid.NewGuid(), other = Guid.NewGuid();
        Assert.That(authority.Acquire(holder, "Cab"), Is.True);
        byte[] zip = Zip(TractorJson, Png(200, 320));

        var refused = host.ImportMachinePicture(Post(other, zip), authority, config);
        Assert.That(refused.Status, Is.EqualTo(403));
        Assert.That(Encoding.UTF8.GetString(refused.Body), Is.EqualTo("view only"));
        var noClient = host.ImportMachinePicture(new SimpleWebServer.PostRequest(new Dictionary<string, string>(), zip), authority, config);
        Assert.That(noClient.Status, Is.EqualTo(403));

        config.ForkExtras.Off = ForkExtra.MapDrawings;
        var off = host.ImportMachinePicture(Post(holder, zip), authority, config);
        Assert.That(off.Status, Is.EqualTo(403));
        Assert.That(Encoding.UTF8.GetString(off.Body), Is.EqualTo("switched off"));
        Assert.That(service.Packs, Is.Empty);

        config.ForkExtras.Off = 0;
        var ok = host.ImportMachinePicture(Post(holder, zip), authority, config);
        Assert.That(ok.Status, Is.EqualTo(200));
        using var reply = JsonDocument.Parse(ok.Body);
        var root = reply.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(root.GetProperty("already").GetBoolean(), Is.False);
            Assert.That(root.GetProperty("name").GetString(), Is.EqualTo("Red <b>tractor</b>"));
            Assert.That(root.GetProperty("kind").GetInt32(), Is.EqualTo(0));
            Assert.That(root.GetProperty("id").GetString(), Is.EqualTo(service.Packs[0].Id));
        });

        var bad = host.ImportMachinePicture(Post(holder, "not a zip"u8.ToArray()), authority, config);
        Assert.That(bad.Status, Is.EqualTo(200), "a pack refused is an answer, with why");
        using var badReply = JsonDocument.Parse(bad.Body);
        Assert.That(badReply.RootElement.GetProperty("ok").GetBoolean(), Is.False);
        Assert.That(badReply.RootElement.GetProperty("kind").GetInt32(), Is.EqualTo(-1));
        Assert.That(badReply.RootElement.GetProperty("message").GetString(), Does.StartWith("The file is not a .zip."));
    }

    [Test]
    public void A_packs_picture_and_zip_are_given_by_its_id_alone()
    {
        var service = Service();
        var host = new RemoteServerHost { MachinePictures = service };
        var pack = service.Import(Zip(TractorJson, Png(200, 320))).Pack!;

        var png = host.MachinePictureFile(pack.Id + ".png");
        Assert.That(png.Status, Is.EqualTo(200));
        Assert.That(png.ContentType, Is.EqualTo("image/png"));
        Assert.That(png.Body, Is.EqualTo(service.ReadPicture(pack.Id)));

        var zip = host.MachinePictureFile(pack.Id + ".zip");
        Assert.That(zip.Status, Is.EqualTo(200));
        Assert.That(zip.ContentType, Is.EqualTo("application/zip"));
        Assert.That(zip.Headers!.Single(h => h.Name == "Content-Disposition").Value, Is.EqualTo("attachment; filename=\"Red--b-tractor--b.zip\""));
        Assert.That(MachinePictureService.ReadZip(zip.Body).Refusal, Is.Null);

        foreach (var file in new[] { pack.Id + ".json", pack.Id.ToUpperInvariant() + ".png", "../../appsettings.json",
                     "0123456789abcdef.png", pack.Id + "/picture.png", "", pack.Id })
            Assert.That(host.MachinePictureFile(file).Status, Is.EqualTo(404), file);
        Assert.That(new RemoteServerHost().MachinePictureFile(pack.Id + ".png").Status, Is.EqualTo(404), "a host without them");
    }

    // ---- The Config frame ----

    private static SceneProjector Projector(ConfigurationStore config, MachinePictureService? pictures)
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        var smartWas = Substitute.For<ISmartWasCalibrationService>();
        smartWas.GetSnapshot().Returns(default(SmartWasSnapshot));
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), config, Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer, smartWas, udp,
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), persist) { MachinePictures = pictures };
    }

    [Test]
    public void The_packs_and_each_profiles_choice_end_the_config_frame()
    {
        var service = Service();
        var config = new ConfigurationStore();
        var p = Projector(config, service);
        // After them, only the XTE display filter's two f64 and what follows (XteDisplayFilterTests).
        const int after = XteDisplayFilterTests.ToEnd, mine = EmptyTail + after;
        byte[] empty = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.That(empty[^mine..^after], Is.EqualTo(new byte[EmptyTail]), "no pack, none chosen");

        long before = p.ConfigFingerprint();
        var tractor = service.Import(Zip(TractorJson, Png(200, 320))).Pack!;
        var drill = service.Import(Zip(DrillJson, Png(200, 320))).Pack!;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a pack imported sends the frame again");
        before = p.ConfigFingerprint();
        config.Vehicle.ImportedPicture = tractor.Id;
        config.Tool.ImportedPicture = drill.Id;
        Assert.That(p.ConfigFingerprint(), Is.Not.EqualTo(before), "a choice sends the frame again");
        byte[] frame = WireCodec.EncodeConfig(p.BuildConfig());
        Assert.That(frame[..(empty.Length - mine)], Is.EqualTo(empty[..^mine]), "every byte before it as before");
        Assert.That(frame[^after..], Is.EqualTo(empty[^after..]), "and the XTE display filter's and what follows after it");

        string read = RunTransport(frame);
        using var doc = JsonDocument.Parse(read);
        var root = doc.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("vehicle").GetString(), Is.EqualTo(tractor.Id));
            Assert.That(root.GetProperty("tool").GetString(), Is.EqualTo(drill.Id));
            var packs = root.GetProperty("packs");
            Assert.That(packs.GetArrayLength(), Is.EqualTo(2));
            var t = packs.EnumerateArray().Single(e => e.GetProperty("id").GetString() == tractor.Id);
            Assert.That(t.GetProperty("name").GetString(), Is.EqualTo("Red <b>tractor</b>"));
            Assert.That(t.GetProperty("author").GetString(), Is.EqualTo("example-farmer"));
            Assert.That(t.GetProperty("licence").GetString(), Is.EqualTo("CC BY 4.0"));
            Assert.That(t.GetProperty("kind").GetInt32(), Is.EqualTo(0));
            Assert.That(t.GetProperty("ppm").GetDouble(), Is.EqualTo(50));
            Assert.That(t.GetProperty("ax").GetDouble(), Is.EqualTo(100));
            Assert.That(t.GetProperty("ay").GetDouble(), Is.EqualTo(300), "a vehicle's a is its rear axle");
            Assert.That(t.GetProperty("by").GetDouble(), Is.EqualTo(165), "and b its front axle");
            Assert.That((t.GetProperty("width").GetInt32(), t.GetProperty("height").GetInt32()), Is.EqualTo((200, 320)));
            var i = packs.EnumerateArray().Single(e => e.GetProperty("id").GetString() == drill.Id);
            Assert.That(i.GetProperty("kind").GetInt32(), Is.EqualTo(5));
            Assert.That(i.GetProperty("ay").GetDouble(), Is.EqualTo(10), "an implement's a is its hitch");
            Assert.That(i.GetProperty("by").GetDouble(), Is.EqualTo(290), "and b.y its working line");
            Assert.That(i.GetProperty("workWidth").GetDouble(), Is.EqualTo(3));
            Assert.That(packs[0].GetProperty("id").GetString(), Is.EqualTo(tractor.Id), "listed by name");
        });

        using var before2 = JsonDocument.Parse(RunTransport(empty[..^mine]));
        Assert.That(before2.RootElement.GetProperty("vehicle").GetString(), Is.EqualTo(""), "a host from before them: none chosen");
        Assert.That(before2.RootElement.GetProperty("packs").GetArrayLength(), Is.Zero);
    }

    [Test]
    public void A_profile_keeps_only_a_pack_id_as_its_choice()
    {
        var config = new ConfigurationStore();
        config.Vehicle.ImportedPicture = "0123456789abcdef";
        Assert.That(config.Vehicle.ImportedPicture, Is.EqualTo("0123456789abcdef"));
        config.Vehicle.ImportedPicture = "../../x";
        Assert.That(config.Vehicle.ImportedPicture, Is.EqualTo(""));
        config.Tool.ImportedPicture = "<script>";
        Assert.That(config.Tool.ImportedPicture, Is.EqualTo(""));
    }

    private static string RunTransport(byte[] frame)
    {
        string hello = Convert.ToBase64String(WireCodec.EncodeHello("c1", SwitchedFeature.WebCards));
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        var script = new StringBuilder("""
            const sockets = [];
            globalThis.window = { addEventListener() {} };
            globalThis.document = { hidden: false, addEventListener() {} };
            globalThis.location = { protocol: 'http:', host: 'host', reload() {} };
            globalThis.setInterval = () => 0;
            globalThis.setTimeout = () => 0;
            class FakeSocket {
              constructor() { this.readyState = 0; sockets.push(this); }
              send() {}
              close() {}
            }
            FakeSocket.CONNECTING = 0; FakeSocket.OPEN = 1;
            globalThis.WebSocket = FakeSocket;

            """);
        script.AppendLine(js);
        script.AppendLine($$"""
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              onConfig: c => process.stdout.write(JSON.stringify({ vehicle: c.vehicle.importedPicture, tool: c.tool.importedPicture, packs: c.machinePictures })),
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    // ---- The page ----

    /// <summary>Runs <c>js/machine-pictures.js</c> in node over fake elements, the packs of <paramref name="packs"/>
    /// (JSON) and the profiles of <paramref name="vehicle"/> and <paramref name="tool"/> (JSON), then <paramref name="body"/>;
    /// <c>out(v)</c> writes.</summary>
    private static string RunPage(string packs, string vehicle, string tool, string body, bool mapDrawings = true)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "machine-pictures.js"));
        var script = new StringBuilder($$"""
            const els = {};
            function fakeEl(id) {
              return { id, hidden: false, value: '', textContent: '', href: '', dataset: {}, children: [], attrs: {}, listeners: {},
                replaceChildren(...c) { this.children = c; }, setAttribute(k, v) { this.attrs[k] = v; },
                addEventListener(t, f) { this.listeners[t] = f; }, blur() {}, click() { this.clicked = true; } };
            }
            for (const block of ['vc-mp', 'tc-mp'])
              for (const part of ['sel', 'import', 'save', 'delete', 'file', 'status', 'hint']) els[block + part] = fakeEl(block + part);
            globalThis.document = { activeElement: null, getElementById: id => els[id] || null, createElement: t => fakeEl(t) };
            globalThis.tr = (s, v) => s.replace(/\{(\w+)\}/g, (m, k) => (v && k in v ? String(v[k]) : m));
            globalThis.FX = { MAP_DRAWINGS: 1 };
            globalThis.extraOn = () => {{(mapDrawings ? "true" : "false")}};
            globalThis.fmtUnit = (v, u, d) => v.toFixed(d) + ' m';
            const sent = [];
            globalThis.cfgSend = (k, v) => sent.push(k + ':' + v);
            globalThis.transport = { send: s => sent.push(s) };
            globalThis.iHoldControl = true;
            globalThis.config = { vehicle: {{vehicle}}, tool: {{tool}} };
            const out = v => process.stdout.write(String(v));
            const lines = id => els[id].children.map(c => c.textContent).join(' / ');
            const options = id => els[id].children.map(c => (c.value || '-') + '=' + c.textContent).join(' / ');

            """);
        script.AppendLine(js);
        script.AppendLine($"MachinePictures.onConfig({{ machinePictures: {packs} }});");
        script.AppendLine(body);
        return Node(script.ToString());
    }

    private const string Packs = """
        [ { id: '00000000000000aa', name: 'Red <b>tractor</b>', author: 'example-farmer', licence: 'CC BY 4.0', kind: 0, ppm: 50,
            ax: 100, ay: 300, bx: 100, by: 165, workWidth: NaN, width: 200, height: 320 },
          { id: '00000000000000bb', name: 'Combine', author: 'someone', licence: 'CC BY 4.0', kind: 1, ppm: 50,
            ax: 100, ay: 300, bx: 100, by: 120, workWidth: NaN, width: 200, height: 320 },
          { id: '00000000000000cc', name: 'Seed drill', author: 'example-farmer', licence: 'CC BY 4.0', kind: 5, ppm: 50,
            ax: 100, ay: 10, bx: NaN, by: 290, workWidth: 3, width: 200, height: 320 } ]
        """;

    private const string Tractor27 = "{ type: 0, wheelbase: 2.7, importedPicture: '00000000000000aa' }";
    private const string Drill3 = "{ type: 3, totalWidth: 3, trailingHitchLength: 4.15, trailingToolToPivotLength: 1.45, workingPointFromHitch: 0, importedPicture: '00000000000000cc' }";

    [Test]
    public void The_list_offers_the_packs_of_the_kind_and_the_hint_says_who_made_the_one_chosen()
    {
        string got = RunPage(Packs, Tractor27, Drill3, """
            out(options('vc-mpsel') + '|' + els['vc-mpsel'].value + '|' + lines('vc-mphint') + '|');
            out(els['vc-mpsave'].hidden + ' ' + els['vc-mpsave'].href + ' ' + ('download' in els['vc-mpsave'].attrs) + '|');
            out(options('tc-mpsel') + '|' + lines('tc-mphint') + '|');
            out((MachinePictures.vehiclePack(config.vehicle) || {}).id + ' ' + (MachinePictures.toolPack(config.tool) || {}).id);
            """);
        Assert.That(got, Is.EqualTo(
            "-=The app's own picture / 00000000000000aa=Red <b>tractor</b> (example-farmer)|00000000000000aa|"
            + "Red <b>tractor</b> by example-farmer, licence CC BY 4.0. Drawing only: guidance, sections and coverage keep the profile's measures.|"
            + "false /machine-pictures/00000000000000aa.zip true|"
            + "-=The app's own picture / 00000000000000cc=Seed drill (example-farmer)|"
            + "Seed drill by example-farmer, licence CC BY 4.0. Drawing only: guidance, sections and coverage keep the profile's measures.|"
            + "00000000000000aa 00000000000000cc"));
    }

    [Test]
    public void A_measure_of_the_drawing_more_than_10_cm_and_a_tenth_off_the_profiles_is_said()
    {
        string got = RunPage(Packs, "{ type: 0, wheelbase: 2.4, importedPicture: '00000000000000aa' }",
            "{ type: 3, totalWidth: 6, trailingHitchLength: 3, trailingToolToPivotLength: 1, importedPicture: '00000000000000cc' }", """
            out(MachinePictures.vehicleNotes(config.vehicle).slice(1).join(' / ') + '|' + MachinePictures.toolNotes(config.tool).slice(1).join(' / ') + '|');
            out([MachinePictures.differs(2.7, 2.65), MachinePictures.differs(0.5, 0.42), MachinePictures.differs(30, 28), MachinePictures.differs(30, 26.5)].join(' '));
            """);
        Assert.That(got, Is.EqualTo(
            "Its wheelbase is 2.70 m, the profile's 2.40 m: it is drawn at its own scale.|"
            + "Its working width is 3.00 m, the profile's 6.00 m: it is drawn at its own scale. / "
            + "Its working line is 5.60 m from the hitch, the profile's 4.00 m: the map paints where the profile says.|"
            + "false false false true"));
        Assert.That(RunPage(Packs, Tractor27, Drill3,
                "out(MachinePictures.vehicleNotes(config.vehicle).length + ' ' + MachinePictures.toolNotes(config.tool).length);"),
            Is.EqualTo("1 1"), "within 10 cm: only who made it");
    }

    [Test]
    public void A_pack_of_another_kind_or_not_in_the_app_leaves_the_apps_own_picture_and_says_so()
    {
        string got = RunPage(Packs, "{ type: 1, wheelbase: 3.5, importedPicture: '00000000000000aa' }",
            "{ type: 3, totalWidth: 3, importedPicture: '00000000000000dd' }", """
            out(MachinePictures.vehicleNotes(config.vehicle)[1] + '|' + MachinePictures.vehiclePack(config.vehicle) + '|');
            out(options('vc-mpsel') + '|');
            out(MachinePictures.toolNotes(config.tool).join(' / ') + '|' + MachinePictures.toolPack(config.tool) + '|');
            out(options('tc-mpsel') + '|' + els['tc-mpsave'].hidden + ' ' + els['tc-mpdelete'].hidden);
            """);
        Assert.That(got, Is.EqualTo(
            "It is a drawing of a tractor: for this vehicle type the map shows the app's own picture.|null|"
            + "-=The app's own picture / 00000000000000aa=Red <b>tractor</b> (example-farmer) / 00000000000000bb=Combine (someone)|"
            + "The drawing chosen is not in this app (its pack was deleted, or the profile came from another computer): the map shows the app's own picture. Import its pack again to see it.|null|"
            + "-=The app's own picture / 00000000000000cc=Seed drill (example-farmer) / 00000000000000dd=Not in this app (00000000000000dd)|true true"));
    }

    [Test]
    public void With_map_drawings_off_no_imported_picture_is_drawn()
    {
        Assert.That(RunPage(Packs, Tractor27, Drill3,
                "out(MachinePictures.vehiclePack(config.vehicle) + ' ' + MachinePictures.toolPack(config.tool) + ' ' + MachinePictures.drawVehicle({}, {}));",
                mapDrawings: false),
            Is.EqualTo("null null false"));
    }

    [Test]
    public void Choosing_a_pack_sends_it_and_delete_asks_for_a_second_press()
    {
        string got = RunPage(Packs, Tractor27, Drill3, """
            globalThis.performance = { now: () => 10000 };
            globalThis.setTimeout = () => 0;
            const sel = els['vc-mpsel'];
            sel.value = ''; sel.listeners.change();
            const del = els['vc-mpdelete'];
            del.listeners.click();
            out(sent.join(',') + '|' + del.textContent + '|');
            del.listeners.click();
            out(sent.join(',') + '|');
            globalThis.iHoldControl = false;
            els['tc-mpimport'].listeners.click();
            out(els['tc-mpstatus'].textContent + ' ' + !!els['tc-mpfile'].clicked);
            """);
        Assert.That(got, Is.EqualTo(
            "vehicle.importedPicture:|Press again to delete|"
            + "vehicle.importedPicture:,machinePictures.delete|00000000000000aa|"
            + "View only: another screen has control false"));
    }

    [Test]
    public void The_example_packs_in_the_docs_import_as_they_are_and_match_their_folders()
    {
        var docs = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(WwwRoot())))!,
            "Docs", "machine-pictures");
        var service = Service();
        foreach (var (name, kind, check) in new (string, MachinePictureKind, Action<MachinePictureInfo>)[]
        {
            ("example-tractor", MachinePictureKind.Tractor, i => Assert.That(i.Wheelbase, Is.EqualTo(2.6).Within(1e-9))),
            ("example-seed-drill", MachinePictureKind.Trailed, i =>
            {
                Assert.That(i.WorkWidth, Is.EqualTo(3.0));
                Assert.That((i.WorkLine - i.Hitch.Y) / i.PixelsPerMetre, Is.EqualTo(3.3).Within(1e-9), "coulters 3.3 m behind the pin");
            }),
        })
        {
            var zip = File.ReadAllBytes(Path.Combine(docs, name + ".zip"));
            var result = service.Import(zip);
            Assert.That(result.Ok, Is.True, name + ": " + result.Message);
            Assert.That(result.Pack!.Info.Kind, Is.EqualTo(kind), name);
            Assert.That(result.Pack.Info.Licence, Is.EqualTo("CC BY 4.0"), name);
            check(result.Pack.Info);
            // The folder beside the zip is what the zip holds (made by Tools/machine-picture-examples.py).
            var (png, json, refusal) = MachinePictureService.ReadZip(zip);
            Assert.That(refusal, Is.Null, name);
            Assert.That(png, Is.EqualTo(File.ReadAllBytes(Path.Combine(docs, name, "picture.png"))), name + " picture.png");
            Assert.That(System.Text.Encoding.UTF8.GetString(json).Replace("\r\n", "\n"),
                Is.EqualTo(File.ReadAllText(Path.Combine(docs, name, "machine.json")).Replace("\r\n", "\n")),
                name + " machine.json");
        }
        Assert.That(service.Packs, Has.Count.EqualTo(2));
    }

    [Test]
    public void The_page_has_both_blocks_hidden_with_map_drawings_and_loads_the_script_after_what_it_uses()
    {
        var page = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        foreach (var prefix in new[] { "vc-mp", "tc-mp" })
            foreach (var part in new[] { "sel", "import", "save", "delete", "file", "status", "hint" })
                Assert.That(page, Does.Contain($"id=\"{prefix}{part}\""), prefix + part);
        Assert.That(page.Split("class=\"mp-block\" data-fx=\"mapDrawings\"").Length - 1, Is.EqualTo(2));
        // It wires its buttons as it loads, so the scripts its handlers call are loaded before it (Docs/WEB_CLIENT.md);
        // the map calls it only while drawing, after every script has loaded.
        int mine = page.IndexOf("/js/machine-pictures.js", StringComparison.Ordinal);
        Assert.That(mine, Is.GreaterThan(0));
        foreach (var before in new[] { "/transport.js", "/i18n.js", "/js/core.js", "/js/cfg-controls.js", "/js/fork-extras.js" })
            Assert.That(page.IndexOf(before, StringComparison.Ordinal), Is.InRange(1, mine - 1), before + " before machine-pictures.js");
        Assert.That(page.IndexOf("/js/frame.js", StringComparison.Ordinal), Is.GreaterThan(mine), "frame.js after it");
        Assert.That(File.ReadAllText(Path.Combine(WwwRoot(), "js", "machine-pictures.js")), Does.Not.Contain("innerHTML"),
            "a pack's words are anybody's: text only");
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-machinepictures-" + Guid.NewGuid().ToString("N") + ".js");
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
