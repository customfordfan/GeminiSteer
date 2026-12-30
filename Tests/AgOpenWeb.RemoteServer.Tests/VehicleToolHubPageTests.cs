// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// The Vehicle &amp; Tool picker's lists show the profiles in use when it opens, and again when the
/// pair in use changes while it is open. Configure Vehicle… and Configure Tool… load the name picked
/// in the list (<c>profile.configureVehicle</c> / <c>profile.configureTool</c>, <c>ProfilePicker</c>),
/// and <c>fillHubList</c> kept whatever was picked last: a name picked on an earlier visit and not
/// loaded, or after New the profile in use before it. The operator then configured, and put in use,
/// another profile than the one the picker shows as Current. The picker's code (<c>js/wizards.js</c>)
/// is run in node, on lists that keep their options and the value picked as a browser's select does,
/// and a profiles frame reaches it as in the page: <c>onProfiles</c> (<c>js/core.js</c>) marks the
/// profiles changed and the next settings frame (<c>renderSettings</c>) refreshes the picker if open.
/// </summary>
[TestFixture]
public class VehicleToolHubPageTests
{
    [Test]
    public void The_picker_opens_on_the_profiles_in_use_whatever_was_picked_on_an_earlier_visit()
    {
        Assert.That(Run("""
            open(); pick('veh', 'Maxxum'); pick('tool', 'Boom'); close();
            open(); show();
            configure('tool');
            """), Is.EqualTo("veh=Puma tool=Drill sent=profile.configureTool|Drill"));
    }

    [Test]
    public void A_name_picked_stays_picked_while_the_profile_in_use_stays_the_same()
    {
        Assert.That(Run("""
            open(); pick('veh', 'Maxxum'); pick('tool', 'Boom');
            frame(); show();
            """), Is.EqualTo("veh=Maxxum tool=Boom"), "a profiles frame that changes nothing in use (another screen's rename)");
    }

    [Test]
    public void After_New_the_list_goes_to_the_new_profile_and_Configure_loads_it()
    {
        Assert.That(Run("""
            open(); pick('tool', 'Boom');
            frame({ activeTool: 'Seeder', tools: ['Drill', 'Boom', 'Seeder'] }); show();
            configure('tool');
            """), Is.EqualTo("veh=Puma tool=Seeder sent=profile.configureTool|Seeder"));
    }

    [Test]
    public void A_name_picked_after_the_profile_in_use_changed_stays_picked_on_the_next_frame()
    {
        // The lists remember the profile in use they were last filled with, so a pick made after a
        // change is kept by the next frame that changes nothing in use.
        Assert.That(Run("""
            open();
            frame({ activeVehicle: 'Maxxum', activeTool: 'Seeder', tools: ['Drill', 'Boom', 'Seeder'] });
            pick('veh', 'Puma'); pick('tool', 'Boom');
            frame({ activeVehicle: 'Maxxum', activeTool: 'Seeder', tools: ['Drill', 'Boom', 'Seeder'] }); show();
            configure('vehicle');
            """), Is.EqualTo("veh=Puma tool=Boom sent=profile.configureVehicle|Puma"));
    }

    [Test]
    public void A_name_picked_that_is_gone_from_the_list_gives_way_to_the_profile_in_use()
    {
        Assert.That(Run("""
            open(); pick('tool', 'Boom');
            frame({ tools: ['Drill'] }); show();
            """), Is.EqualTo("veh=Puma tool=Drill"), "the profile picked deleted from another screen");
    }

    [Test]
    public void A_name_box_showing_the_name_picked_follows_the_list_and_a_name_typed_is_kept()
    {
        // New and Rename read the name box; a pick puts its name there. A list moved back to the
        // profile in use took the box with it only when the box still showed the name picked.
        Assert.That(Run("""
            open(); pick('veh', 'Maxxum'); pick('tool', 'Boom'); type('tool', 'Boom 2'); close();
            open(); out(`vehName=${HUB.vehName.value} toolName=${HUB.toolName.value}`);
            """), Is.EqualTo("vehName=Puma toolName=Boom 2"));
    }

    [Test]
    public void A_name_typed_is_kept_even_when_it_is_the_name_picked()
    {
        // The box is the operator's once typed in, whatever it holds: here the same name the list
        // showed, typed for New, and the list then moving back to the profile in use.
        Assert.That(Run("""
            open(); pick('tool', 'Boom'); type('tool', 'Boom'); close();
            open(); out(`toolName=${HUB.toolName.value}`);
            """), Is.EqualTo("toolName=Boom"));
    }

    [Test]
    public void A_profiles_frame_with_the_picker_closed_leaves_it_for_the_next_open()
    {
        Assert.That(Run("""
            open(); pick('tool', 'Boom'); close();
            frame({ activeTool: 'Seeder', tools: ['Drill', 'Boom', 'Seeder'] }); show(); out(' | ');
            open(); show();
            """), Is.EqualTo("veh=Puma tool=Boom | veh=Puma tool=Seeder"));
    }

    // A new tool by its implement (fork only): the list above the tool's name box, on the page's own IMPLEMENT_PICTURES.
    [Test]
    public void An_implement_chosen_names_the_new_tool_and_New_sends_its_picture_and_type()
    {
        Assert.That(Run("""
            open(); implement(5); out(HUB.toolName.value + ' '); press('new', 'tool'); out(sent.join(','));
            """), Is.EqualTo("Manure spreader profile.new|tool\tManure spreader\t5\ttrailing"));
    }

    [Test]
    public void The_name_an_implement_gives_can_be_changed_and_a_name_already_typed_is_kept()
    {
        Assert.That(Run("""
            open(); implement(5); type('tool', 'Muckspreader'); press('new', 'tool');
            type('tool', 'Old Joe'); implement(30); press('new', 'tool');
            out(sent.join(','));
            """), Is.EqualTo("profile.new|tool\tMuckspreader\t5\ttrailing,profile.new|tool\tOld Joe\t30\trear"));
    }

    [Test]
    public void The_name_an_implement_gives_is_a_free_one_and_changes_with_the_implement()
    {
        Assert.That(Run("""
            frame({ tools: ['Drill', 'Boom', 'MANURE spreader', 'Manure spreader 2'] });
            open(); implement(5); out(HUB.toolName.value);
            implement(2); out(' | ' + HUB.toolName.value);
            implement(''); out(' | ' + HUB.toolName.value + ' | ');
            pick('tool', 'Boom'); implement(26); out(HUB.toolName.value);
            """), Is.EqualTo("Manure spreader 3 | Front sprayer boom |  | Power harrow + seed drill"));
    }

    [Test]
    public void The_name_of_the_tool_just_made_is_not_kept_for_the_next_one()
    {
        Assert.That(Run("""
            open(); implement(5); type('tool', 'Muckspreader'); press('new', 'tool');
            frame({ activeTool: 'Muckspreader', tools: ['Drill', 'Boom', 'Muckspreader'] });
            implement(2); out(HUB.toolName.value);
            """), Is.EqualTo("Front sprayer boom"));
    }

    [Test]
    public void The_implement_chosen_is_let_go_once_the_tool_is_made_a_profile_is_picked_or_the_picker_opens_again()
    {
        Assert.That(Run("""
            const row = () => out(`[${HUB.implement.value}]`);
            open(); implement(5); frame(); row();
            frame({ activeTool: 'Manure spreader', tools: ['Drill', 'Boom', 'Manure spreader'] }); row();
            implement(5); pick('tool', 'Boom'); row();
            implement(5); close(); open(); row();
            type('tool', 'Plain'); press('new', 'tool'); out(sent.join(','));
            """), Is.EqualTo("[5][][][]profile.new|tool\tPlain"), "a tool with no implement chosen is made as before");
    }

    [Test]
    public void The_implements_are_those_of_the_vehicle_in_use()
    {
        Assert.That(Run("""
            const ids = () => out(HUB.implement.options.map(o => o.value).filter(v => v).length + ' ');
            open(); ids(); implement(5);
            vehicleType = 1; settingsFrame(); ids(); out(`[${HUB.implement.value}] `); implement(3); out(HUB.toolName.value);
            """), Is.EqualTo("29 2 [] Grain header"));
    }

    [Test]
    public void With_the_map_drawings_off_a_new_tool_has_no_implement()
    {
        Assert.That(Run("""
            open(); implement(5); drawings = false; press('new', 'tool'); out(sent.join(','));
            """), Is.EqualTo("profile.new|tool\tManure spreader"));
    }

    [Test]
    public void The_name_of_every_implement_can_name_a_profile_in_every_language()
    {
        // ProfileNames refuses what no file can be called; a translation may hold a colon, a slash or its own comma.
        var names = Run("""
            const fs = require('fs'), dir = process.env.AOW_I18N;
            for (const file of ['', ...fs.readdirSync(dir).filter(f => f.endsWith('.json'))]) {
              const words = file ? JSON.parse(fs.readFileSync(dir + '/' + file, 'utf8')) : {};
              globalThis.tr = s => words[s] || s;
              for (const q of IMPLEMENT_PICTURES) out(file + '\t' + q.id + '\t' + implementProfileName(q, []) + '\n');
            }
            """).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).ToList();
        Assert.That(names, Has.Count.GreaterThan(31 * 10));
        Assert.Multiple(() =>
        {
            foreach (var n in names)
                Assert.That(AgOpenWeb.Services.Profile.ProfileNames.WhyNot(n[2]), Is.Null, string.Join(' ', n));
        });
    }

    [Test]
    public void A_profiles_frame_and_every_way_the_picker_opens_call_it_as_the_tests_do()
    {
        // The tests open the picker as lnOpen does (refreshHub(), no argument); a profiles frame runs
        // the page's own lines (FrameCode).
        foreach (var file in new[] { "left-nav.js", "field-builder.js" })
            Assert.That(Js(file), Does.Contain("lnOpen('vehtoolhub', 'ln-vehicle', refreshHub)"), file);
        Assert.That(Js("left-nav.js"), Does.Contain("if (onOpen) onOpen();"));
        var all = string.Concat(Directory.GetFiles(Path.Combine(WwwRoot(), "js"), "*.js").Select(File.ReadAllText));
        Assert.That(Regex.Matches(all, @"lnOpen\('vehtoolhub'").Count, Is.EqualTo(2),
            "a new way to open the picker: check it starts on the profiles in use");
    }

    // Fork (6 Dec 2026): the lines the fork wrote first, kept beside the tests that run them.
    [Test]
    public void Opening_the_picker_shows_the_profiles_in_use_and_a_frame_keeps_a_pick_only_while_they_stay()
    {
        var wizards = File.ReadAllText(Path.Combine(WwwRoot(), "js", "wizards.js"));
        // A name picked is kept only when asked, and only if it is still in the list.
        Assert.That(wizards, Does.Contain("sel.value = keepPick && entries.some(e => e.name === prev) ? prev : activeName;"));
        // Kept only by a profiles frame, and only while that column's profile in use is the one shown.
        Assert.That(wizards, Does.Contain("const keepVeh = keepPick === true && profiles.activeVehicle === hubShownVeh;"));
        Assert.That(wizards, Does.Contain("const keepTool = keepPick === true && profiles.activeTool === hubShownTool;"));
        Assert.That(wizards, Does.Contain("if (document.getElementById('vehtoolhub').classList.contains('open')) refreshHub(true); }"));

        // Every way the picker opens calls refreshHub with no argument (lnOpen calls onOpen()): the
        // lists start on the profiles in use.
        foreach (var file in new[] { "left-nav.js", "field-builder.js" })
        {
            var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", file));
            Assert.That(js, Does.Contain("lnOpen('vehtoolhub', 'ln-vehicle', refreshHub)"), file);
        }
        var all = string.Concat(Directory.GetFiles(Path.Combine(WwwRoot(), "js"), "*.js").Select(File.ReadAllText));
        Assert.That(Regex.Matches(all, @"lnOpen\('vehtoolhub'").Count, Is.EqualTo(2),
            "a new way to open the picker: check it starts on the profiles in use");
    }

    private static string Run(string body)
    {
        var script = new StringBuilder("""
            const sent = [];
            let vehicleType = 0, drawings = true;
            const FX = { MAP_DRAWINGS: 1 }, extraOn = () => drawings;
            const cfgGet = key => key === 'vehicle.type' ? vehicleType : 0;
            const buttons = {};
            for (const kind of ['vehicle', 'tool']) for (const act of ['new', 'delete', 'rename', 'reset'])
              buttons[act + kind] = { dataset: { kind, act }, addEventListener(type, fn) { this.press = fn; } };
            // A select as a browser keeps one: its options, and a value that is one of them or ''.
            function element(id) {
              const el = {
                id, textContent: '', disabled: false, options: [], _value: '', listeners: {},
                classList: { open: false, contains(c) { return c === 'open' && this.open; } },
                set innerHTML(v) { this.options = []; this._value = ''; },
                appendChild(o) { this.options.push(o); if (this.options.length === 1) this._value = o.value; },
                get value() { return this._value; },
                set value(v) { this._value = this.options.length === 0 ? v : (this.options.some(o => o.value === v) ? v : ''); },
                replaceChildren(...rows) { this.innerHTML = ''; this.append(...rows); },
                append(...rows) { for (const r of rows) for (const o of r.rows || [r]) this.appendChild(o); },   // an optgroup's own
                blur() {},
                addEventListener(type, fn) { (this.listeners[type] ||= []).push(fn); },
                fire(type) { for (const fn of this.listeners[type] || []) fn({ stopPropagation() {} }); },
              };
              return el;
            }
            const elements = {};
            globalThis.document = {
              getElementById: id => (elements[id] ||= element(id)),
              querySelectorAll: q => q === '#vehtoolhub .hub-cbtn' ? Object.values(buttons) : [],
              createElement: tag => tag === 'optgroup' ? { rows: [], append(...o) { this.rows.push(...o); } } : { value: '', textContent: '' },
            };
            globalThis.tr = (s, v) => s.replace(/\{(\w+)\}/g, (_, k) => v && k in v ? v[k] : '');
            globalThis.transport = { send: m => sent.push(m) };
            globalThis.lnOpen = () => {};
            globalThis.lnCloseAll = () => {};
            globalThis.showConfirm = () => {};
            const named = names => names.map(n => ({ name: n, preview: n }));
            let profiles = null, profilesDirty = false;
            const start = { activeVehicle: 'Puma', activeTool: 'Drill', vehicles: ['Puma', 'Maxxum'], tools: ['Drill', 'Boom'] };

            """);
        script.AppendLine(Pictures());
        script.AppendLine(HubCode());
        script.AppendLine(FrameCode());
        script.AppendLine("""
            const out = v => process.stdout.write(String(v));
            let last = { ...start };
            const hub = document.getElementById('vehtoolhub');
            const profilesFrame = p => { last = { ...last, ...p }; return { ...last, vehicles: named(last.vehicles), tools: named(last.tools) }; };
            profiles = profilesFrame({});
            const open = () => { hub.classList.open = true; refreshHub(); };   // lnOpen calls onOpen() with no argument
            const close = () => { hub.classList.open = false; };
            const frame = p => { handlers.onProfiles(profilesFrame(p || {})); settingsFrame(); };   // as the page takes one
            const pick = (kind, name) => { const l = kind === 'veh' ? HUB.vehList : HUB.toolList; l.value = name; l.fire('change'); };
            const type = (kind, name) => { const box = kind === 'veh' ? HUB.vehName : HUB.toolName; box.value = name; box.fire('input'); };
            const implement = id => { HUB.implement.value = String(id); HUB.implement.fire('change'); };
            const press = (act, kind) => buttons[act + kind].press({ stopPropagation() {} });
            const show = () => out(`veh=${HUB.vehList.value} tool=${HUB.toolList.value}`);
            const configure = kind => { document.getElementById(kind === 'vehicle' ? 'vth-vehconfig' : 'vth-toolconfig').fire('pointerdown'); out(' sent=' + sent.join(',')); };
            """);
        script.AppendLine(body);
        var path = Path.Combine(Path.GetTempPath(), "aow-hub-" + Guid.NewGuid().ToString("N") + ".js");
        File.WriteAllText(path, script.ToString());
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            start.Environment["AOW_I18N"] = Path.Combine(WwwRoot(), "i18n");
            start.ArgumentList.Add(path);   // one argument, whatever the temporary folder's name holds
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

    /// <summary>The picker's code in <c>js/wizards.js</c>, from its heading to the Configure buttons.</summary>
    private static string HubCode()
    {
        var m = Regex.Match(Js("wizards.js"),
            @"\n// ---- Vehicle & Tool picker hub ----\n.*?populateToolCfg\(true\)\);\n\}\);", RegexOptions.Singleline);
        Assert.That(m.Success, Is.True, "the picker's code is in js/wizards.js");
        return m.Value;
    }

    /// <summary>
    /// The page's own lines a profiles frame goes through: <c>onProfiles</c> in <c>js/core.js</c>'s
    /// frame handlers, and <c>renderSettings</c>' refresh of the picker in <c>js/wizards.js</c>.
    /// </summary>
    private static string FrameCode()
    {
        var onProfiles = Regex.Match(Js("core.js"), @"^\s*onProfiles\(p\) \{[^\n]*\},\r?$", RegexOptions.Multiline);
        Assert.That(onProfiles.Success, Is.True, "onProfiles is in js/core.js's frame handlers");
        var refresh = Regex.Match(Js("wizards.js"), @"^\s*if \(profilesDirty\) \{[^\n]*\}\r?$", RegexOptions.Multiline);
        Assert.That(refresh.Success, Is.True, "renderSettings refreshes the picker on a profiles frame");
        var config = Regex.Match(Js("wizards.js"), @"^\s*if \([^\n]*'vehtoolhub'[^\n]* fillHubImplements\(false\);\r?$", RegexOptions.Multiline);
        Assert.That(config.Success, Is.True, "renderSettings looks at the vehicle's implements on a config frame");
        return "const handlers = {\n" + onProfiles.Value + "\n};\nfunction settingsFrame() {\n" + config.Value + "\n" + refresh.Value + "\n}";
    }

    /// <summary>The page's own rows of implements (<c>js/map-draw.js</c>), their drawing left out.</summary>
    private static string Pictures()
    {
        var m = Regex.Match(Js("map-draw.js"), @"\nconst IMPLEMENT_PICTURES = \[\r?\n.*?\n\];", RegexOptions.Singleline);
        Assert.That(m.Success, Is.True, "IMPLEMENT_PICTURES is in js/map-draw.js");
        return Regex.Replace(m.Value, @", draw: \w+|, swaths: \w+", "");
    }

    private static string Js(string file) => File.ReadAllText(Path.Combine(WwwRoot(), "js", file));

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AgOpenWeb.sln"))) dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "Could not locate repo root (AgOpenWeb.sln) from test base dir.");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
