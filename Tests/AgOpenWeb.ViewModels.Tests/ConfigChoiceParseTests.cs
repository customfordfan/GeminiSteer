// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.RemoteWiring;
using NUnit.Framework;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>A choice from a list (the implement's picture, the painted area's look) is a whole number as the page sends it,
/// never rounded: "1.4" rounded to 1 picked a picture nobody chose (Sourcery on fork #331). Whole-number settings still
/// round a decimal (#112).</summary>
[TestFixture]
public class ConfigChoiceParseTests
{
    [TestCase("0", 0)]
    [TestCase("3", 3)]
    [TestCase("24", 24)]
    public void A_whole_number_is_a_choice(string val, int expected)
    {
        Assert.That(RemoteServerWiring.TryParseChoice(val, out var i), Is.True);
        Assert.That(i, Is.EqualTo(expected));
    }

    [TestCase("1.4")]
    [TestCase("0.6")]
    [TestCase("2.0")]
    [TestCase("NaN")]
    [TestCase("")]
    [TestCase("abc")]
    public void Anything_else_is_no_choice(string val) =>
        Assert.That(RemoteServerWiring.TryParseChoice(val, out _), Is.False);

    [Test]
    public void A_whole_number_setting_still_rounds_a_decimal()
    {
        Assert.That(RemoteServerWiring.TryParseRoundedInt("1.4", out var i), Is.True);
        Assert.That(i, Is.EqualTo(1));
    }
}
