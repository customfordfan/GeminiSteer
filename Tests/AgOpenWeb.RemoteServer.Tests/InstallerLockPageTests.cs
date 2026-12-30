// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The installer lock on the page (fork only; Derek, an installer, 19 Dec 2026): its state is in the Status frame's tail
/// (u8, u32, f32, f32), before the distance to the base, read by <c>transport.js</c> only when the frame has it; the page's list of parts is the host's;
/// the buttons of a part locked are hidden (<c>data-il</c>) and its panels refused and closed; the lock's own page sends
/// the lock's commands. <c>js/installer-lock.js</c> is run in node, the page's elements stood in for.
/// </summary>
[TestFixture]
public class InstallerLockPageTests
{
    /// <summary>The Status frame's tail bytes this adds.</summary>
    public const int TailBytes = 1 + 4 + 4 + 4;

    /// <summary>The bytes written after it: the distance to the base (<see cref="DistanceToBaseTests"/>).</summary>
    public const int After = DistanceToBaseTests.TailBytes;

    private static readonly StatusDto Base = Projector().BuildStatus();

    private static SceneProjector Projector()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        var autoSteer = Substitute.For<IAutoSteerService>();
        autoSteer.LastSteerData.Returns(new SteerModuleData(0, 0, 0, false, false, false, false, 0));
        var persist = Substitute.For<IPersistentStateService>();
        persist.State.Returns(new PersistentAppState());
        var udp = Substitute.For<IUdpCommunicationService>();
        udp.GetLocalIpAddresses().Returns(new[] { "192.168.5.10" });
        return new SceneProjector(new ApplicationState(), Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), autoSteer,
            Substitute.For<ISmartWasCalibrationService>(), udp, Substitute.For<INtripProfileService>(),
            Substitute.For<IFieldService>(), settings, Substitute.For<IVehicleProfileService>(), persist);
    }

    private static readonly InstallerLockDto Locked =
        new(InstallerLockDto.PinSetBit | InstallerLockDto.LockedBit, 1 | 2 | 4, float.NaN, 0f);

    // ── the frame ────────────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void It_is_in_the_Status_frame_s_tail_always_written()
    {
        byte[] none = WireCodec.EncodeStatus(Base),
            locked = WireCodec.EncodeStatus(Base with { InstallerLock = Locked }),
            waiting = WireCodec.EncodeStatus(Base with
            {
                InstallerLock = new InstallerLockDto(InstallerLockDto.PinSetBit | InstallerLockDto.LockedBit | InstallerLockDto.WaitingBit,
                    15, float.NaN, 42.5f),
            });
        int at = locked.Length - After - TailBytes;
        Assert.Multiple(() =>
        {
            Assert.That(locked.Length, Is.EqualTo(none.Length), "always written");
            Assert.That(locked[..at], Is.EqualTo(none[..at]), "every byte before it as before");
            Assert.That(locked[at], Is.EqualTo(3), "a PIN set, locked");
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(locked.AsSpan(at + 1)), Is.EqualTo(7u), "the parts chosen");
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(locked.AsSpan(at + 5)), Is.NaN, "no time to the lock: locked");
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(waiting.AsSpan(at + 9)), Is.EqualTo(42.5f), "the seconds to wait");
            Assert.That(waiting[at], Is.EqualTo(7));
            // a host without the lock (a rig's own backend): nothing locked
            Assert.That(none[at], Is.Zero);
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(none.AsSpan(at + 1)), Is.Zero);
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(none.AsSpan(at + 5)), Is.NaN);
            Assert.That(BinaryPrimitives.ReadSingleLittleEndian(none.AsSpan(at + 9)), Is.Zero);
        });
    }

    [Test]
    public void The_page_reads_it_when_the_frame_has_it_and_nothing_from_an_older_host()
    {
        byte[] frame = WireCodec.EncodeStatus(Base with
        {
            InstallerLock = new InstallerLockDto(InstallerLockDto.PinSetBit, 1 | 2 | 4 | 8, 1700.5f, 0f),
        });
        byte[] locked = WireCodec.EncodeStatus(Base with { InstallerLock = Locked });
        Assert.Multiple(() =>
        {
            Assert.That(RunTransport(frame), Is.EqualTo("pin=true locked=false waiting=false items=15 relock=1700.5 wait=0 loop=0|"));
            Assert.That(RunTransport(locked), Is.EqualTo("pin=true locked=true waiting=false items=7 relock=NaN wait=0 loop=0|"));
            Assert.That(RunTransport(frame[..^(After + TailBytes)]), Is.EqualTo("none loop=0|"), "a host from before it");
            Assert.That(RunTransport(frame[..^(After + 5)]), Is.EqualTo("none loop=0|"), "a frame cut short is not read as it");
        });
    }

    // ── the page and the host agree ──────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void The_page_s_parts_are_the_host_s_with_the_same_bits_keys_names_and_order()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "installer-lock.js"));
        var page = Regex.Matches(js, @"\{ key: '(\w+)', bit: (\d+), name: tr\('([^']*)'\) \}")
            .Select(m => (m.Groups[1].Value, uint.Parse(m.Groups[2].Value), m.Groups[3].Value)).ToArray();
        var host = InstallerLock.All.Select(i => (i.Key, (uint)i.Item, i.Name)).ToArray();
        Assert.That(page, Is.EqualTo(host));
        Assert.That(js, Does.Contain($"const IL_PIN_MIN = {InstallerLock.MinPinLength}, IL_PIN_MAX = {InstallerLock.MaxPinLength};"));
    }

    [Test]
    public void Every_part_has_its_buttons_marked_and_every_mark_names_a_part()
    {
        var html = File.ReadAllText(Path.Combine(WwwRoot(), "index.html"));
        var keys = InstallerLock.All.Select(i => i.Key).ToHashSet();
        var marked = Regex.Matches(html, @"data-il=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
        var notes = Regex.Matches(html, @"data-il-note=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "installer-lock.js"));
        var panels = Regex.Matches(Regex.Match(js, @"const IL_PANELS = \{(?<b>[^}]*)\}").Groups["b"].Value, @"(\w+): '(\w+)'")
            .Select(m => (id: m.Groups[1].Value, key: m.Groups[2].Value)).ToList();
        Assert.Multiple(() =>
        {
            foreach (var k in marked.Concat(notes).Concat(panels.Select(p => p.key)))
                Assert.That(keys, Does.Contain(k), "a mark of no part: " + k);
            foreach (var k in keys)
                Assert.That(marked, Does.Contain(k), "the buttons of " + k + " are hidden while it is locked");
            foreach (var (id, _) in panels)
                Assert.That(html, Does.Contain($"id=\"{id}\""), "a panel the page has: " + id);
            // the doors each part is named after
            foreach (var (id, key) in new[]
                     {
                         ("tl-wizard", "steerWizard"), ("as-wizard", "steerWizard"), ("ln-autosteer", "autoSteer"),
                         ("tl-rollcorr", "roll"), ("fm-reset", "resets"), ("vth-vehconfig", "vehicle"),
                         ("vth-toolconfig", "tool"), ("fm-forkextras", "forkPages"), ("fm-barbuttons", "forkPages"),
                     })
                Assert.That(Regex.IsMatch(html, $@"<[^>]*\bid=""{id}""[^>]*\bdata-il=""{key}""|<[^>]*\bdata-il=""{key}""[^>]*\bid=""{id}"""),
                    Is.True, id + " is marked " + key);
            // the lock's own way in is never locked
            Assert.That(Regex.IsMatch(html, @"<[^>]*\bid=""fm-installerlock""[^>]*\bdata-il="), Is.False);
            Assert.That(html, Does.Contain("<script src=\"/js/installer-lock.js\"></script>"));
        });
    }

    [Test]
    public void The_AutoSteer_settings_left_open_are_exactly_those_saved_as_how_the_guidance_is_shown()
    {
        // InstallerLock.NotTheSteering: every other autosteer. setting is locked with the AutoSteer page, a new one too.
        var helpers = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.Helpers.cs"));
        var display = Regex.Matches(helpers, @"case ""(autosteer\.\w+)"":[^\n]*SaveAutoSteerDisplaySettings")
            .Select(m => m.Groups[1].Value).ToHashSet();
        var all = Regex.Matches(helpers, @"case ""(autosteer\.\w+)"":").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Multiple(() =>
        {
            Assert.That(display, Is.EquivalentTo(InstallerLock.NotTheSteering));
            Assert.That(all.Except(display), Does.Contain("autosteer.maxSteerAngle"), "the rest: the steering");
            foreach (var key in all.Except(display))
                Assert.That(InstallerLock.Owner("config.set", key + ":1"), Is.EqualTo((InstallerLockItem.AutoSteer, true)), key);
        });
    }

    [Test]
    public void The_host_s_door_is_before_every_other_and_the_lock_s_commands_need_control()
    {
        var wiring = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.cs"));
        int door = wiring.IndexOf("ApplyInstallerLock(installerLock, server, cmd, arg)", StringComparison.Ordinal);
        int extras = wiring.IndexOf("case \"extras.set\":", StringComparison.Ordinal);
        int gate = wiring.IndexOf("FeatureSwitches.Allows(cmd, arg", StringComparison.Ordinal);
        var helpers = File.ReadAllText(Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteWiring", "RemoteServerWiring.Helpers.cs"));
        var observers = Regex.Match(helpers, @"ObserverIds = new\(\)\s*\{(?<b>.*?)\n    \};", RegexOptions.Singleline).Groups["b"].Value;
        Assert.Multiple(() =>
        {
            Assert.That(door, Is.GreaterThan(0));
            Assert.That(door, Is.LessThan(extras), "before the Fork Extras page's own commands");
            Assert.That(door, Is.LessThan(gate));
            Assert.That(observers, Is.Not.Empty);
            Assert.That(observers, Does.Not.Contain("\"lock."), "only the screen in control sets, opens or locks it");
        });
        var left = File.ReadAllText(Path.Combine(WwwRoot(), "js", "left-nav.js"));
        var wizards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        var core = File.ReadAllText(Path.Combine(WwwRoot(), "js", "core.js"));
        Assert.Multiple(() =>
        {
            Assert.That(Regex.IsMatch(left, @"function lnOpen\([^)]*\) \{\s*(//[^\n]*\n\s*)?if \(typeof installerLockRefuses === 'function' && installerLockRefuses\(panelId\)\) return;"),
                Is.True, "a panel of a part locked is not opened, from any button");
            Assert.That(wizards, Does.Contain("installerLockRefuses('steerwizard')"));
            Assert.That(core, Does.Contain("InstallerLockPage.onStatus();"));
        });
    }

    // ── the page ─────────────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void Locked_the_parts_buttons_are_hidden_and_a_note_shown_and_open_they_come_back()
    {
        var r = Run("""
            statusBar = { installerLock: lockOf({ locked: true, items: 1 | 4 }) };
            InstallerLockPage.onStatus();
            out(['tl-wizard', 'fm-reset', 'vc-roll', 'vc-roll-note'].map(hid).join(',') + '|');
            statusBar = { installerLock: lockOf({ locked: false, items: 1 | 4, relockS: 1700 }) };
            InstallerLockPage.onStatus();
            out(['tl-wizard', 'fm-reset', 'vc-roll', 'vc-roll-note'].map(hid).join(',') + '|');
            statusBar = {};   // a host from before the lock
            InstallerLockPage.onStatus();
            out(['tl-wizard', 'vc-roll', 'vc-roll-note'].map(hid).join(','));
            """);
        Assert.That(r, Is.EqualTo("true,false,true,false|false,false,false,true|false,false,true"));
    }

    [Test]
    public void A_panel_of_a_part_just_locked_is_closed_and_one_of_another_part_is_left_open()
    {
        var r = Run("""
            el('toolcfg').classList.add('open');
            statusBar = { installerLock: lockOf({ locked: true, items: 2 }) };
            InstallerLockPage.onStatus();
            out(closed + ',' + isOpen('toolcfg') + '|');
            el('smartwas').classList.add('open');
            statusBar = { installerLock: lockOf({ locked: true, items: 2 | 32 }) };
            InstallerLockPage.onStatus();
            out(closed + ',' + isOpen('smartwas') + ',' + isOpen('toolcfg'));
            """);
        Assert.That(r, Is.EqualTo("0,true|1,false,false"));
    }

    [Test]
    public void A_panel_of_a_part_locked_is_refused_with_the_part_named()
    {
        var r = Run("""
            statusBar = { installerLock: lockOf({ locked: true, items: 1 | 2 }) };
            out([installerLockRefuses('steerwizard'), installerLockRefuses('smartwas'), installerLockRefuses('toolcfg'),
                 installerLockRefuses('networkio')].join(',') + '|' + toasts.join(';') + '|');
            statusBar = { installerLock: lockOf({ locked: false, items: 1 | 2, relockS: 60 }) };
            out(installerLockRefuses('steerwizard') + ',' + installerLockRefuses('autosteercfg'));
            """);
        Assert.That(r, Is.EqualTo("true,true,false,false|"
            + "Locked by the installer: Steer Wizard. Unlock it in File › Installer Lock.;"
            + "Locked by the installer: AutoSteer Configuration, Smart WAS and Tune on Line. Unlock it in File › Installer Lock.|"
            + "false,false"));
    }

    [Test]
    public void With_no_PIN_the_page_lists_the_parts_and_sets_a_PIN_typed_twice()
    {
        var r = Run("""
            statusBar = { installerLock: lockOf({ pinSet: false, items: 15 }) };
            el('fm-installerlock').press();
            const p = el('installerlock');
            out(opened.join(',') + '|' + el('il-state').textContent + '|');
            out(rows().map(b => b.textContent + (b.disabled ? '-' : '')).join(',') + '|');
            out(['il-set', 'il-unlock', 'il-openbox'].map(id => el(id).hidden).join(',') + '|');
            rows()[5].press(); rows()[0].press();
            el('il-pin1').value = '12'; el('il-pin2').value = '12'; el('il-set-go').press();
            el('il-pin1').value = '2468'; el('il-pin2').value = '2469'; el('il-set-go').press();
            el('il-pin1').value = ' 2468 '; el('il-pin2').value = '2468'; el('il-set-go').press();
            out(sent.join(';') + '|' + toasts.join(';') + '|' + el('il-pin1').value + el('il-pin2').value);
            """);
        Assert.That(r, Is.EqualTo("installerlock|No PIN set: nothing is locked. Tick what to lock, then set a PIN.|"
            + "Locked,Locked,Locked,Locked,Not locked,Not locked,Not locked,Not locked|"
            + "false,true,true|"
            + "lock.items|tool|1;lock.items|steerWizard|0;lock.setPin|2468|"
            + "The PIN must be 4 to 8 digits.;The two PINs are not the same.|"));
    }

    [Test]
    public void Locked_the_choice_cannot_be_changed_and_the_PIN_is_sent_by_the_button_or_Enter()
    {
        var r = Run("""
            statusBar = { installerLock: lockOf({ locked: true, items: 7 }) };
            el('fm-installerlock').press();
            out(el('il-state').textContent + '|' + rows().every(b => b.disabled) + '|');
            out(['il-set', 'il-unlock', 'il-openbox'].map(id => el(id).hidden).join(',') + '|');
            rows()[0].press();
            el('il-pin').value = '2468'; el('il-unlock-go').press();
            el('il-pin').value = '1357'; el('il-pin').dispatchEvent({ type: 'keydown', key: 'Enter' });
            el('il-pin').value = ''; el('il-unlock-go').press();
            out(sent.join(';') + '|' + el('il-pin').value + '|');
            statusBar = { installerLock: lockOf({ locked: true, items: 7, waiting: true, waitS: 41.2 }) };
            InstallerLockPage.onStatus();
            out(el('il-state').textContent + '|' + el('il-unlock-go').disabled);
            """);
        Assert.That(r, Is.EqualTo("Locked. The parts ticked are hidden and refused until the PIN is given.|true|"
            + "true,false,true|"
            + "lock.unlock|2468;lock.unlock|1357||"
            + "Wrong PIN too many times: wait 42 s.|true"));
    }

    [Test]
    public void Open_it_says_when_it_locks_again_and_locks_changes_or_removes_the_PIN()
    {
        var r = Run("""
            statusBar = { installerLock: lockOf({ locked: false, items: 7, relockS: 1700 }) };
            el('fm-installerlock').press();
            out(el('il-state').textContent + '|' + rows().some(b => b.disabled) + '|');
            out(['il-set', 'il-unlock', 'il-openbox'].map(id => el(id).hidden).join(',') + '|');
            el('il-new1').value = '1111'; el('il-new2').value = '1111'; el('il-change-go').press();
            el('il-lock-go').press();
            el('il-remove-go').press();
            out(sent.join(';') + '|' + confirms.join(';'));
            """);
        Assert.That(r, Is.EqualTo("Open: it locks again 29 min after the last use, at the next start, or with Lock Now.|false|"
            + "true,true,false|"
            + "lock.setPin|1111;lock.lock;lock.removePin|"
            + "Remove PIN: Remove the PIN? Nothing is locked until a PIN is set again."));
    }

    [Test]
    public void A_page_not_connected_sends_nothing_and_keeps_what_was_typed()
    {
        var r = Run("""
            connState = 'connecting…';
            statusBar = { installerLock: lockOf({ locked: true, items: 7 }) };
            el('fm-installerlock').press();
            el('il-pin').value = '2468'; el('il-unlock-go').press();
            out(sent.length + '|' + el('il-pin').value);
            """);
        Assert.That(r, Is.EqualTo("0|2468"));
    }

    // installer-lock.js with the page's elements and helpers stood in for.
    private static string Run(string body)
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "installer-lock.js"));
        var script = new StringBuilder("""
            let statusBar = null, connState = 'connected', closed = 0;
            const sent = [], toasts = [], confirms = [], opened = [];
            const transport = { send: c => sent.push(c) };
            const tr = (s, v) => s.replace(/\{(\w+)\}/g, (_, k) => (v && k in v ? String(v[k]) : '{' + k + '}'));
            const showToast = m => toasts.push(m);
            const showConfirm = (t, m, yes) => { confirms.push(t + ': ' + m); yes(); };
            const LN_NAV_PANELS = [];
            globalThis.PointerEvent = class { constructor(type) { this.type = type; } stopPropagation() {} };
            const all = [];
            class El {
              constructor(id, attrs = {}) {
                this.id = id; this.attrs = attrs; this.cls = new Set(); this.children = []; this.handlers = {};
                this.hidden = false; this.value = ''; this.disabled = false; this.textContent = '';
                all.push(this);
              }
              get classList() {
                const s = this.cls;
                return { add: c => s.add(c), remove: c => s.delete(c), contains: c => s.has(c),
                         toggle: (c, on) => { if (on === undefined) on = !s.has(c); if (on) s.add(c); else s.delete(c); return on; } };
              }
              set className(v) { this.cls = new Set(v.split(' ').filter(Boolean)); }
              get className() { return [...this.cls].join(' '); }
              set innerHTML(v) { this.children = []; }
              appendChild(c) { this.children.push(c); return c; }
              append(...cs) { this.children.push(...cs); }
              addEventListener(t, f) { (this.handlers[t] ||= []).push(f); }
              dispatchEvent(e) { if (!e.stopPropagation) e.stopPropagation = () => {}; for (const f of this.handlers[e.type] || []) f(e); }
              press() { this.dispatchEvent({ type: 'pointerdown' }); }
              querySelectorAll(sel) { return sel === '.il-pin' ? ['il-pin1', 'il-pin2', 'il-pin', 'il-new1', 'il-new2'].map(el) : []; }
            }
            const byId = new Map();
            const el = (id, attrs) => { if (!byId.has(id)) byId.set(id, new El(id, attrs)); return byId.get(id); };
            const document = {
              getElementById: el,
              createElement: () => new El(''),
              querySelectorAll: sel => {
                const m = /^\[data-il(-note)?="(\w+)"\]$/.exec(sel);
                return m ? all.filter(e => (m[1] ? e.attrs.ilNote : e.attrs.il) === m[2]) : [];
              },
            };
            el('tl-wizard', { il: 'steerWizard' }); el('fm-reset', { il: 'resets' });
            el('vc-roll', { il: 'roll' }); el('vc-roll-note', { ilNote: 'roll' }).classList.add('il-hidden');
            const isOpen = id => el(id).classList.contains('open');
            const lnCloseAll = () => { closed++; for (const e of all) e.classList.remove('open'); };
            const lnOpen = (id, nav, onOpen) => { opened.push(id); el(id).classList.add('open'); if (onOpen) onOpen(); };
            const hid = id => el(id).classList.contains('il-hidden');
            const rows = () => el('il-list').children.map(r => r.children[1]);
            const lockOf = o => Object.assign({ pinSet: true, locked: false, waiting: false, items: 0, relockS: NaN, waitS: 0 }, o);

            """);
        script.AppendLine(js);
        script.AppendLine("const out = v => process.stdout.write(String(v));");
        script.AppendLine(body);
        return Node(script.ToString());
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
            const out = v => process.stdout.write(String(v));
            const deliver = (s, b64) => { const b = Buffer.from(b64, 'base64'); s.onmessage({ data: b.buffer.slice(b.byteOffset, b.byteOffset + b.length) }); };
            window.RemoteTransport.create({
              onStatusBar: s => {
                const l = s.installerLock;
                out((l ? 'pin=' + l.pinSet + ' locked=' + l.locked + ' waiting=' + l.waiting + ' items=' + l.items
                  + ' relock=' + l.relockS + ' wait=' + l.waitS : 'none') + ' loop=' + s.controlLoopHz + '|');
              },
            }).start();
            sockets[0].readyState = 1; sockets[0].onopen();
            deliver(sockets[0], '{{hello}}');
            deliver(sockets[0], '{{Convert.ToBase64String(frame)}}');
            """);
        return Node(script.ToString());
    }

    private static string Node(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "aow-installerlock-" + Guid.NewGuid().ToString("N") + ".js");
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

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return dir!.FullName;
    }

    private static string WwwRoot() => Path.Combine(RepoRoot(), "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
}
