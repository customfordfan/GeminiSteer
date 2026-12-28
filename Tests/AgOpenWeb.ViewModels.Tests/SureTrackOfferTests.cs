// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Track;
using AgOpenWeb.ViewModels.SureTrack;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// A field that opens with saved SureTrack rows asks "SureTrack Lines Available - Use Them?" (fork only,
/// <c>SureTrackController</c>); closest-line finding needs no setting, so it is on by default.
/// </summary>
[TestFixture]
public class SureTrackOfferTests
{
    private static Track Row(bool visible = true) =>
        Track.FromRow("Row 1", new List<Vec3> { new(0, 0, 0), new(0, 50, 0) }).With(t => t.IsVisible = visible);

    [Test]
    public void A_shown_row_is_worth_offering()
    {
        Assert.That(SureTrackController.HasRowsToOffer(new[] { Row() }), Is.True);
    }

    [Test]
    public void Hidden_rows_and_plain_lines_are_not_offered()
    {
        var line = new Track { Name = "AB", Points = new List<Vec3> { new(0, 0, 0), new(0, 100, 0) } };
        Assert.That(SureTrackController.HasRowsToOffer(new[] { Row(visible: false), line }), Is.False);
        Assert.That(SureTrackController.HasRowsToOffer(Array.Empty<Track>()), Is.False);
    }

    [Test]
    public void The_closest_row_is_chosen_without_any_setting()
    {
        Assert.That(new GuidanceConfig().IsAutoSelectRowEnabled, Is.True);
    }
}

internal static class TrackTestExtensions
{
    public static Track With(this Track track, Action<Track> change) { change(track); return track; }
}
