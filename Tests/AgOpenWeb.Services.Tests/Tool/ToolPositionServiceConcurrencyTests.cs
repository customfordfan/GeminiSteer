// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Tool;

namespace AgOpenWeb.Services.Tests.Tool;

/// <summary>
/// Verifies #313 commit 5b: ToolPositionService publishes a consistent
/// snapshot to readers even under concurrent Update + ResetTrailingState
/// + reads. Each reader observation must come from a single Update — no
/// torn reads where ToolPosition is from update N and HitchPosition is
/// from update N+1.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class ToolPositionServiceConcurrencyTests
{
    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var tool = ConfigurationStore.Instance.Tool;
        tool.Width = 6;
        tool.WorkingPointFromHitch = 0; // the rigid tool at the rear axle, as before #547
        ConfigurationStore.Instance.Vehicle.ThreePointHitchLength = 0;
        tool.IsToolRearFixed = true;
        tool.IsToolTrailing = false;
        tool.Offset = 0;
    }

    [Test]
    public void ToolPosition_UnderConcurrentWrites_ReturnsConsistentVec3()
    {
        // Vec3 is 24 bytes (3 doubles). Without the snapshot pattern, a
        // mid-write read would split bytes from two writes and produce a
        // garbage value. Writer flips between two well-separated positions;
        // the reader observation must match one of them exactly.
        var service = new ToolPositionService(ConfigurationStore.Instance);

        var poseA = new Vec3(100, 200, 0);
        var poseB = new Vec3(500, 600, 0);

        service.Update(poseA, 0);

        using var cts = new CancellationTokenSource();
        int torn = 0;
        var readers = new Task[6];
        for (int i = 0; i < readers.Length; i++)
        {
            readers[i] = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var pos = service.ToolPosition;
                    bool isA = pos.Easting == 100 && pos.Northing == 200;
                    bool isB = pos.Easting == 500 && pos.Northing == 600;
                    if (!isA && !isB)
                        Interlocked.Increment(ref torn);
                }
            });
        }

        var writerEnd = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.05);
        bool useA = false;
        while (Stopwatch.GetTimestamp() < writerEnd)
        {
            service.Update(useA ? poseA : poseB, 0);
            useA = !useA;
        }
        cts.Cancel();
        Task.WaitAll(readers);

        Assert.That(torn, Is.EqualTo(0),
            "Each ToolPosition read must return a Vec3 from one full Update, never a torn mix");
    }

    [Test]
    public void SectionPosition_UnderConcurrentWrites_TakesPositionAndHeadingFromOneUpdate()
    {
        // A section's position needs the tool's position and heading from the same update: the
        // writer flips between two poses with different headings, and each section position
        // read must be one of the two, never A's position turned by B's heading.
        var service = new ToolPositionService(ConfigurationStore.Instance);
        var poseA = new Vec3(100, 200, 0);
        var poseB = new Vec3(500, 600, Math.PI / 2);
        service.Update(poseA, poseA.Heading);
        var expectA = service.GetSectionPosition(0, 1, 1);
        service.Update(poseB, poseB.Heading);
        var expectB = service.GetSectionPosition(0, 1, 1);

        using var cts = new CancellationTokenSource();
        int torn = 0;
        var readers = new Task[4];
        for (int i = 0; i < readers.Length; i++)
            readers[i] = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var p = service.GetSectionPosition(0, 1, 1);
                    bool isA = p.Easting == expectA.Easting && p.Northing == expectA.Northing && p.Heading == expectA.Heading;
                    bool isB = p.Easting == expectB.Easting && p.Northing == expectB.Northing && p.Heading == expectB.Heading;
                    if (!isA && !isB) Interlocked.Increment(ref torn);
                }
            });

        var writerEnd = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.05);
        bool useA = false;
        while (Stopwatch.GetTimestamp() < writerEnd)
        {
            var pose = useA ? poseA : poseB;
            service.Update(pose, pose.Heading);
            useA = !useA;
        }
        cts.Cancel();
        Task.WaitAll(readers);

        Assert.That(torn, Is.EqualTo(0), "a section position must come from one update's position and heading");
    }

    [Test]
    public void Pose_UnderConcurrentWrites_TakesPositionAndHeadingFromOneUpdate()
    {
        // The in-turn fence check places the implement's points from its position and heading: the writer flips
        // between two poses with different headings, and each pose read must be one of the two whole, never A's
        // position with B's heading (Sourcery on fork #686: read as two properties, the control loop could publish
        // between them).
        var service = new ToolPositionService(ConfigurationStore.Instance);
        var poseA = new Vec3(100, 200, 0);
        var poseB = new Vec3(500, 600, Math.PI / 2);
        service.Update(poseA, poseA.Heading);
        var expectA = (service.ToolPosition, service.ToolHeading);
        service.Update(poseB, poseB.Heading);
        var expectB = (service.ToolPosition, service.ToolHeading);
        Assert.That(expectA.ToolHeading, Is.Not.EqualTo(expectB.ToolHeading), "the two poses have different headings");

        // The writer starts only once every reader is reading, and the reads made while it writes are counted: a reader
        // scheduled after the writer ended read nothing, and a broken pose passed (Sourcery on fork #686).
        using var cts = new CancellationTokenSource();
        var readers = new Task[4];
        using var started = new CountdownEvent(readers.Length);
        int torn = 0, writing = 0;
        long readsWhileWriting = 0;
        for (int i = 0; i < readers.Length; i++)
            readers[i] = Task.Run(() =>
            {
                bool signalled = false;
                while (!cts.IsCancellationRequested)
                {
                    bool duringWrites = Volatile.Read(ref writing) == 1;
                    var p = service.Pose;
                    bool isA = p.Position == expectA.ToolPosition && p.Heading == expectA.ToolHeading;
                    bool isB = p.Position == expectB.ToolPosition && p.Heading == expectB.ToolHeading;
                    if (!isA && !isB || !p.HasPosition) Interlocked.Increment(ref torn);
                    if (duringWrites && Volatile.Read(ref writing) == 1) Interlocked.Increment(ref readsWhileWriting);
                    if (!signalled)
                    {
                        signalled = true;
                        started.Signal();
                    }
                }
            });

        bool allReading = started.Wait(TimeSpan.FromSeconds(10));
        if (allReading)
        {
            Volatile.Write(ref writing, 1);
            var writerEnd = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.05);
            bool useA = false;
            while (Stopwatch.GetTimestamp() < writerEnd)
            {
                var pose = useA ? poseA : poseB;
                service.Update(pose, pose.Heading);
                useA = !useA;
            }
            Volatile.Write(ref writing, 0);
        }
        cts.Cancel();
        Task.WaitAll(readers);

        Assert.Multiple(() =>
        {
            Assert.That(allReading, Is.True, "every reader reading before the writer starts");
            Assert.That(Interlocked.Read(ref readsWhileWriting), Is.GreaterThan(0), "poses read while the writer wrote");
            Assert.That(torn, Is.EqualTo(0), "a pose must come from one update's position and heading");
        });
    }

    [Test]
    public void Pose_BeforeTheFirstUpdate_HasNoPosition()
    {
        var service = new ToolPositionService(ConfigurationStore.Instance);
        Assert.That(service.Pose.HasPosition, Is.False);
        service.Update(new Vec3(1, 2, 0), 0);
        Assert.That(service.Pose with { Rig = 0 },
            Is.EqualTo(new ToolPose(service.ToolPosition, service.ToolHeading, true) { Pivot = new Vec3(1, 2, 0) }));
    }

    [Test]
    public void Pose_CarriesTheStampOfTheSettingsItWasWorkedOutWith()
    {
        // A place worked out with other settings that place the implement on the tractor carries another stamp, so a
        // check that keeps a start (the in-turn fence check) can tell a change of the settings from the implement's
        // own move, however late the update that takes the change comes (Sourcery on fork #686).
        var tool = ConfigurationStore.Instance.Tool;
        double angleBefore = tool.TrailingMaxAngle, offsetBefore = tool.Offset;
        try
        {
            var service = new ToolPositionService(ConfigurationStore.Instance);
            service.Update(new Vec3(1, 2, 0), 0);
            int first = service.Pose.Rig;
            service.Update(new Vec3(1, 3, 0), 0);
            Assert.That(service.Pose.Rig, Is.EqualTo(first), "the same settings: the same stamp");

            tool.TrailingMaxAngle = angleBefore + 10;
            Assert.That(service.Pose.Rig, Is.EqualTo(first), "the place not worked out again yet: still the old settings'");
            service.Update(new Vec3(1, 4, 0), 0);
            int second = service.Pose.Rig;
            Assert.That(second, Is.Not.EqualTo(first), "worked out with another drawbar angle");

            tool.Offset = offsetBefore + 0.5;
            service.ResetTrailingState(new Vec3(1, 5, 0), 0);
            Assert.That(service.Pose.Rig, Is.Not.EqualTo(second), "snapped with another offset");

            tool.TrailingMaxAngle = angleBefore;
            tool.Offset = offsetBefore;
            service.Update(new Vec3(1, 6, 0), 0);
            Assert.That(service.Pose.Rig, Is.EqualTo(first), "the settings put back: their stamp again");
        }
        finally
        {
            tool.TrailingMaxAngle = angleBefore;
            tool.Offset = offsetBefore;
        }
    }

    [Test]
    public void Pose_PlaceAndHeadingAreTheSameWhateverTheOffset()
    {
        // The place carries no side offset (the section spans carry it, #446): the in-turn fence check adds the offset
        // it reads itself, so a place worked out before an offset changed is the same place after it, and the centre it
        // gets is that one offset's (Sourcery on fork #686). Only the stamp tells the two updates apart.
        var tool = ConfigurationStore.Instance.Tool;
        double offsetBefore = tool.Offset;
        try
        {
            var service = new ToolPositionService(ConfigurationStore.Instance);
            tool.Offset = 0;
            service.Update(new Vec3(10, 20, 0.4), 0.4);
            var none = service.Pose;
            tool.Offset = 3.2;
            service.Update(new Vec3(10, 20, 0.4), 0.4);
            var offset = service.Pose;
            Assert.Multiple(() =>
            {
                Assert.That(offset.Position, Is.EqualTo(none.Position), "the same place");
                Assert.That(offset.Heading, Is.EqualTo(none.Heading), "the same heading");
                Assert.That(offset.Rig, Is.Not.EqualTo(none.Rig), "another stamp");
            });
        }
        finally
        {
            tool.Offset = offsetBefore;
        }
    }

    [Test]
    public void Update_AllocatesNothing()
    {
        // The 100 Hz control tick runs Update: it allocated a 128-byte snapshot object every
        // tick. The published state is now a value behind a seqlock.
        var service = new ToolPositionService(ConfigurationStore.Instance);
        for (int i = 0; i < 100; i++) service.Update(new Vec3(i * 0.03, 0, 0), 0);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) service.Update(new Vec3(i * 0.03, 0, 0), 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.EqualTo(0), "Update allocated " + allocated + " bytes over 10,000 calls");
    }

    [Test]
    public void Update_AndResetTrailingState_AreSerialized()
    {
        // Concurrent Update + ResetTrailingState shouldn't corrupt the snapshot.
        // Smoke: run both for a short burst, verify no exception and final
        // snapshot reflects one of the two writers' poses.
        var service = new ToolPositionService(ConfigurationStore.Instance);
        service.Update(new Vec3(0, 0, 0), 0);

        using var cts = new CancellationTokenSource();
        var updater = Task.Run(() =>
        {
            int n = 0;
            while (!cts.IsCancellationRequested)
            {
                service.Update(new Vec3(n, n, 0), 0.5);
                n++;
            }
        });
        var resetter = Task.Run(() =>
        {
            int n = 0;
            while (!cts.IsCancellationRequested)
            {
                service.ResetTrailingState(new Vec3(n + 10000, n + 10000, 0), 1.5);
                n++;
            }
        });

        Thread.Sleep(50);
        cts.Cancel();
        Task.WaitAll(updater, resetter);

        // No assertion on final state beyond "didn't crash" — the point is
        // that the lock keeps internal Torriem state consistent across
        // interleaved writers.
        Assert.Pass();
    }
}
