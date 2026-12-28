// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>The field's ground points as a download (<c>/elevation.csv</c>), for a spreadsheet.</summary>
[TestFixture]
public class ElevationExportTests
{
    [Test]
    public void The_fields_points_are_given_as_a_file_to_save()
    {
        var host = new RemoteServerHost { ElevationCsvProvider = () => "latitude,longitude\r\n41.1,-95.2\r\n" };
        var r = host.ElevationTable();
        Assert.That(r.Status, Is.EqualTo(200));
        Assert.That(r.ContentType, Does.StartWith("text/csv"));
        Assert.That(r.Headers!.Single(h => h.Name == "Content-Disposition").Value, Is.EqualTo("attachment"));
        Assert.That(Encoding.UTF8.GetString(r.Body), Does.EndWith("41.1,-95.2\r\n"));
    }

    [Test]
    public void With_no_ground_logged_there_is_no_file()
    {
        Assert.That(new RemoteServerHost { ElevationCsvProvider = () => null }.ElevationTable().Status, Is.EqualTo(404));
        Assert.That(new RemoteServerHost().ElevationTable().Status, Is.EqualTo(404));
    }
}
