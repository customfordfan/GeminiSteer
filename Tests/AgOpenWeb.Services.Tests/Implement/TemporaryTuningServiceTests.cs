// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests.Implement;

/// <summary>TEMPORARY (Docs/TEMPORARY_TUNING.md): the tuning page's numbers and the read-only live feed.</summary>
[TestFixture]
public class TemporaryTuningServiceTests
{
    private sealed class Timers : IUiTimerFactory
    {
        public IUiTimer Create() => new ManualUiTimer();
    }

    private sealed class Store : HttpMessageHandler
    {
        public readonly List<(string Url, string Body)> Sent = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Sent.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(token)));
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
    }

    private ConfigurationStore _config = null!;
    private IGpsPipelineService _pipeline = null!;
    private string _folder = null!;
    private Store _github = null!;
    private ImplementSteerService _steer = null!;

    [SetUp]
    public void SetUp()
    {
        _config = new ConfigurationStore();
        _pipeline = Substitute.For<IGpsPipelineService>();
        _folder = Path.Combine(Path.GetTempPath(), "aow-tuning-" + Guid.NewGuid().ToString("N"));
        _github = new Store();
        _steer = new ImplementSteerService(_config, new InlineUiDispatcher(), new Timers(), _pipeline, folder: _folder);
    }

    [TearDown]
    public void TearDown()
    {
        _github.Dispose();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private TemporaryTuningService Service() =>
        new(_steer, new InlineUiDispatcher(), new Timers(), _pipeline, handler: _github);

    [Test]
    public void The_usual_numbers_are_the_ones_the_app_has_built_in()
    {
        var t = TemporaryTuning.Default;
        Assert.That(TemporaryTuning.Numbers.Select(n => t.Get(n.Key)), Is.EqualTo(TemporaryTuning.Numbers.Select(n => n.Default)));
    }

    [Test]
    public void A_number_changed_by_hand_reaches_the_cycle_is_kept_and_can_be_put_back()
    {
        var service = Service();
        service.Set("lookAhead", 3);
        Assert.That(_steer.Tune.LookAheadSeconds, Is.EqualTo(3));
        _steer.Tick();
        Assert.That(_steer.Link.Settings.Tune.LookAheadSeconds, Is.EqualTo(3));

        _steer = new ImplementSteerService(_config, new InlineUiDispatcher(), new Timers(), _pipeline, folder: _folder);
        Service();
        Assert.That(_steer.Tune.LookAheadSeconds, Is.EqualTo(3), "kept over a restart");

        Service().Reset();
        Assert.That(_steer.Tune, Is.EqualTo(TemporaryTuning.Default));
    }

    [Test]
    public void Nothing_changes_with_AutoSteer_on_or_outside_the_range()
    {
        var service = Service();
        var told = new List<string>();
        service.Notice += told.Add;
        service.Set("lookAhead", 40);
        _pipeline.IsAutoSteerEngaged.Returns(true);
        service.Set("lookAhead", 3);
        service.Reset();
        Assert.That(_steer.Tune, Is.EqualTo(TemporaryTuning.Default));
        Assert.That(told, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task The_feed_sends_no_position_and_never_shows_the_key()
    {
        var service = Service();
        service.SetFeedPlace("someone/feed", "secret-key");
        service.SetFeed(true);
        service.Tick();
        await service.SendAsync();

        Assert.That(service.Json, Does.Not.Contain("secret-key"));
        Assert.That(_github.Sent, Has.Count.EqualTo(1));
        Assert.That(_github.Sent[0].Url, Does.StartWith("https://api.github.com/repos/someone/feed/contents/feed/"));
        var content = JsonDocument.Parse(_github.Sent[0].Body).RootElement.GetProperty("content").GetString()!;
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(content));
        Assert.That(text, Does.Contain("\nL,"));
        Assert.That(text, Does.Not.Contain("secret-key"));

        var header = ImplementGpsLog.Header.Split(',');
        Assert.That(TemporaryTuningService.Columns, Is.SubsetOf(header));
        foreach (var banned in header.Where(c => c.EndsWith("_lat") || c.EndsWith("_lon") || c.EndsWith("_alt") || c.EndsWith("_e") || c.EndsWith("_n") || c == "told"))
            Assert.That(TemporaryTuningService.Columns, Does.Not.Contain(banned));
    }

    [Test]
    public void A_bad_storage_place_is_refused()
    {
        var service = Service();
        var told = new List<string>();
        service.Notice += told.Add;
        service.SetFeedPlace("https://example.com/x", "k");
        service.SetFeed(true);
        Assert.That(told, Has.Count.EqualTo(2));
    }
}
