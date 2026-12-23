// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using System.Text.RegularExpressions;

namespace XenoAtom.Mdns.Tests;

/// <summary>The table of the rules in <c>readme.md</c> names tests, and they have to be there.</summary>
[TestClass]
public partial class RuleTableTests
{
    [TestMethod]
    public void Tests_in_the_table_exist()
    {
        var tests = typeof(RuleTableTests).Assembly.GetTypes().SelectMany(static type => type.GetMethods()).Where(static method => method.GetCustomAttribute<TestMethodAttribute>() is not null).Select(static method => method.Name).ToHashSet();
        tests.Add(nameof(WireInspector));
        var rows = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "readme.md")).Where(static line => line.StartsWith('|') && char.IsAsciiLetterOrDigit(line[2])).Select(static line => line.Split('|')).Where(static cells => cells.Length == 5 && cells[1].Trim() != "Section").ToArray();
        Assert.IsGreaterThan(90, rows.Length);
        foreach (var row in rows)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(row[3]), row[2]);
            foreach (Match match in TestName().Matches(row[3])) Assert.IsTrue(tests.Contains(match.Groups[1].Value), $"There is no test {match.Groups[1].Value}");
        }
    }

    [GeneratedRegex("`([A-Za-z0-9]+_\\w+|WireInspector)`")]
    private static partial Regex TestName();
}
