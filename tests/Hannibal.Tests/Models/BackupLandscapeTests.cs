using FluentAssertions;
using Hannibal.Models;

namespace Hannibal.Tests.Models;

/// <summary>
/// The landscape page (BAK-120): every rule is drawn, and folders are judged one by one.
/// </summary>
public class BackupLandscapeTests
{
    private static readonly Storage _pc = _storage(1, "pc");
    private static readonly Storage _nas = _storage(2, "nas");
    private static readonly Storage _onedrive = _storage(3, "onedrive");
    private static readonly Storage _dropbox = _storage(4, "dropbox");

    private int _nextId = 1;

    private static Storage _storage(int id, string name) => new() { Id = id, UriSchema = name, Technology = "local" };

    private Rule _rule(string name, Storage from, string fromPath, Storage to, string toPath) => new()
    {
        Id = _nextId++,
        Name = name,
        Operation = Rule.RuleOperation.Copy,
        SourceEndpoint = new Endpoint { StorageId = from.Id, Storage = from, Path = fromPath },
        DestinationEndpoint = new Endpoint { StorageId = to.Id, Storage = to, Path = toPath }
    };

    private static BackupLandscape _landscape(params Rule[] rules) => new(rules, [_pc, _nas, _onedrive, _dropbox]);

    /// <summary>One text per line, "+" for a green and "-" for a red folder.</summary>
    private static string[] _draw(BackupLandscape.Panel panel) => panel.Lines.Select(line =>
        string.Concat(line.Folders.Select((f, i) =>
            $"{(f.IsWritten ? "-" : "+")}{f.Storage.UriSchema}:{f.Path}" + (i == line.Arrows.Count
                ? ""
                : line.Arrows[i].Direction switch
                {
                    BackupLandscape.Direction.Right => " > ",
                    BackupLandscape.Direction.Left => " < ",
                    _ => " <> "
                })))).ToArray();

    private static IEnumerable<string> _drawnRules(BackupLandscape landscape)
        => landscape.Panels.SelectMany(p => p.Lines).SelectMany(l => l.Arrows).SelectMany(a => a.RuleNames);

    private static IEnumerable<string> _circleRules(BackupLandscape landscape)
        => landscape.Panels.SelectMany(p => p.Lines).SelectMany(l => l.Arrows)
            .Where(a => a.IsCircle).SelectMany(a => a.RuleNames);


    [Fact]
    public void TwoStoragesThatBackUpToEachOther_AreOnePanelWithArrowsInBothDirections()
    {
        var landscape = _landscape(
            _rule("docs", _dropbox, "docs", _onedrive, "backup/docs"),
            _rule("photos", _onedrive, "photos", _dropbox, "backup/photos"));

        var panel = landscape.Panels.Should().ContainSingle().Subject;
        panel.Storages.Should().Equal(_dropbox, _onedrive);
        _draw(panel).Should().Equal(
            "+dropbox:docs > -onedrive:backup/docs",
            "-dropbox:backup/photos < +onedrive:photos");
        _circleRules(landscape).Should().BeEmpty();
    }

    [Fact]
    public void Chain_IsOneLine()
    {
        var landscape = _landscape(
            _rule("second", _nas, "/work/", _onedrive, "work"),
            _rule("first", _pc, "work", _nas, "work"));

        _draw(landscape.Panels.Should().ContainSingle().Subject)
            .Should().Equal("+pc:work > -nas:/work/ > -onedrive:work");
    }

    [Fact]
    public void BackupWithinOneStorage_HasTheStorageOnBothSides()
    {
        var landscape = _landscape(_rule("r", _nas, "work", _nas, "backup"));

        var panel = landscape.Panels.Should().ContainSingle().Subject;
        panel.Storages.Should().Equal(_nas, _nas);
        _draw(panel).Should().Equal("+nas:work > -nas:backup");
    }

    [Fact]
    public void FoldersToTheSameStorage_AreAllDrawn()
    {
        var landscape = _landscape(
            _rule("docs", _pc, "docs", _nas, "docs"),
            _rule("photos", _pc, "photos", _nas, "photos"));

        _draw(landscape.Panels.Should().ContainSingle().Subject)
            .Should().Equal("+pc:docs > -nas:docs", "+pc:photos > -nas:photos");
    }

    [Fact]
    public void FolderWithTwoDestinations_StartsALineForEach()
    {
        var landscape = _landscape(
            _rule("a", _pc, "docs", _nas, "docs"),
            _rule("b", _nas, "docs", _dropbox, "docs"),
            _rule("c", _nas, "docs", _onedrive, "docs"));

        landscape.Panels.SelectMany(_draw).Should().Equal(
            "+pc:docs > -nas:docs > -dropbox:docs",
            "-nas:docs > -onedrive:docs");
    }

    [Fact]
    public void SeveralRulesBetweenTheSameFolders_ShareAnArrow()
    {
        var landscape = _landscape(
            _rule("daily", _pc, "docs", _nas, "docs"),
            _rule("weekly", _pc, "docs/", _nas, "/docs"));

        landscape.Panels.Single().Lines.Single().Arrows.Single().RuleNames.Should().Equal("daily", "weekly");
    }

    [Fact]
    public void SameStoragesInAnotherOrder_AreAnotherPanel()
    {
        // In the panel of the first line, an arrow of the second would pass over a storage.
        var landscape = _landscape(
            _rule("a1", _pc, "a", _nas, "a"), _rule("a2", _nas, "a", _onedrive, "a"),
            _rule("b1", _pc, "b", _onedrive, "b"), _rule("b2", _onedrive, "b", _nas, "b"),
            _rule("c1", _onedrive, "c", _nas, "c"), _rule("c2", _nas, "c", _pc, "c"));

        landscape.Panels.Should().HaveCount(2);
        landscape.Panels.SelectMany(_draw).Should().BeEquivalentTo(
            "+onedrive:c > -nas:c > -pc:c",
            "-onedrive:a < -nas:a < +pc:a",
            "+pc:b > -onedrive:b > -nas:b");
    }

    [Fact]
    public void TwoFoldersThatCopyToEachOther_HaveADoubleArrowAndNoOriginal()
    {
        var landscape = _landscape(
            _rule("there", _pc, "docs", _nas, "docs"),
            _rule("back", _nas, "docs", _pc, "docs"));

        var panel = landscape.Panels.Should().ContainSingle().Subject;
        _draw(panel).Should().Equal("-nas:docs <> -pc:docs");
        _circleRules(landscape).Should().BeEquivalentTo("there", "back");
        panel.Lines.Single().Arrows.Single().RuleNames.Should().BeEquivalentTo("there", "back");
    }

    [Fact]
    public void CircleOfThree_IsDrawnUntilItIsBackAtItsStart_WithWhatFollows()
    {
        var landscape = _landscape(
            _rule("1", _nas, "x", _onedrive, "x"),
            _rule("2", _onedrive, "x", _pc, "x"),
            _rule("3", _pc, "x", _nas, "x"),
            _rule("out", _pc, "x", _dropbox, "x"));

        landscape.Panels.SelectMany(_draw).Should().Equal(
            "-nas:x > -onedrive:x > -pc:x > -nas:x",
            "-pc:x > -dropbox:x");
        _circleRules(landscape).Should().Equal("1", "2", "3");
    }

    [Fact]
    public void CircleThroughAFolderAroundAnother_IsMarked()
    {
        // The second rule copies what the first one has written back into its source.
        var landscape = _landscape(
            _rule("a", _pc, "", _nas, "pc"),
            _rule("b", _nas, "", _pc, "nas"));

        _circleRules(landscape).Should().BeEquivalentTo("a", "b");
    }

    [Fact]
    public void RulesIntoAndOutOfACircle_AreNotPartOfIt()
    {
        // The last storage comes first by name. Its line must not start before the circle.
        var landscape = _landscape(
            _rule("in", _pc, "x", _onedrive, "x"),
            _rule("there", _onedrive, "x", _nas, "x"),
            _rule("back", _nas, "x", _onedrive, "x"),
            _rule("out", _nas, "x", _dropbox, "x"));

        landscape.Panels.SelectMany(_draw).Should().Equal("+pc:x > -onedrive:x <> -nas:x > -dropbox:x");
        _circleRules(landscape).Should().BeEquivalentTo("there", "back");
    }

    [Fact]
    public void WhatFollowsACircle_IsDrawnAfterItAndInOneLine()
    {
        var landscape = _landscape(
            _rule("there", _pc, "x", _onedrive, "x"),
            _rule("back", _onedrive, "x", _pc, "x"),
            _rule("out", _pc, "x", _dropbox, "x"),
            _rule("further", _dropbox, "x", _nas, "x"));

        landscape.Panels.SelectMany(_draw).Should().Equal("-onedrive:x <> -pc:x > -dropbox:x > -nas:x");
    }

    [Fact]
    public void SecondDestination_FollowsTheLineItBranchesFrom()
    {
        var landscape = _landscape(
            _rule("1", _dropbox, "p", _nas, "a"),
            _rule("2", _nas, "a", _onedrive, "c"),
            _rule("3", _nas, "a", _onedrive, "d"),
            _rule("4", _pc, "q", _nas, "b"));

        landscape.Panels.SelectMany(_draw).Should().Equal(
            "+dropbox:p > -nas:a > -onedrive:c",
            "-nas:a > -onedrive:d",
            "+pc:q > -nas:b");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RuleThatDoesNothing_IsMarkedAndMakesNoCircle_ButItsDestinationStaysRed(bool isFirst)
    {
        // Lines start with the storage that is first by name.
        var (original, copy) = isFirst ? (_pc, _nas) : (_nas, _pc);
        var there = _rule("there", original, "x", copy, "x");
        var back = _rule("back", copy, "x", original, "x");
        back.Operation = Rule.RuleOperation.Nop;

        var landscape = _landscape(there, back);

        const string name = "back (Nop, does nothing)";
        _drawnRules(landscape).Should().BeEquivalentTo("there", name);
        _circleRules(landscape).Should().BeEmpty();
        landscape.Panels.SelectMany(p => p.Lines).SelectMany(l => l.Arrows)
            .Should().OnlyContain(a => a.Direction != BackupLandscape.Direction.Both);
        var folder = landscape.Storages.Single(s => s.Storage == original).Folders.Single();
        folder.Folder.IsWritten.Should().BeTrue();
        folder.WrittenBy.Should().Equal(name);
        folder.ReadBy.Should().Equal("there");
        landscape.Storages.Single(s => s.Storage == copy).Folders.Single().ReadBy.Should().Equal(name);
    }

    [Fact]
    public void FolderInsideAWrittenOne_IsWritten()
    {
        var landscape = _landscape(
            _rule("a", _pc, "data", _nas, "data"),
            _rule("b", _nas, "data/photos", _onedrive, "photos"));

        landscape.Panels.SelectMany(_draw).Should().Contain("-nas:data/photos > -onedrive:photos");
    }

    [Fact]
    public void FolderAroundWrittenOnes_IsSafeAndNamesThem()
    {
        var landscape = _landscape(
            _rule("a", _pc, "lib", _nas, "usr/lib"),
            _rule("b", _pc, "deep", _nas, "usr/lib/deep"),
            _rule("c", _nas, "usr", _onedrive, "usr"),
            _rule("d", _pc, "other", _nas, "usr2"));

        var folder = landscape.Storages.Single(s => s.Storage == _nas).Folders.Single(f => f.Folder.Path == "usr").Folder;
        folder.IsWritten.Should().BeFalse();
        folder.WrittenParts.Should().Equal("usr/lib");
    }

    [Fact]
    public void Storages_ListTheirFoldersWithTheRules_AndThoseWithoutRulesAreEmpty()
    {
        var landscape = _landscape(
            _rule("a", _pc, "docs", _nas, "docs"),
            _rule("b", _nas, "docs/", _onedrive, "docs"),
            _rule("c", _nas, "music", _onedrive, "music"));

        landscape.Storages.Select(s => s.Storage).Should().Equal(_dropbox, _nas, _onedrive, _pc);
        landscape.Storages[0].Folders.Should().BeEmpty();

        var nas = landscape.Storages[1].Folders;
        nas.Select(f => (f.Folder.Path, f.Folder.IsWritten)).Should().Equal(("docs", true), ("music", false));
        nas[0].WrittenBy.Should().Equal("a");
        nas[0].ReadBy.Should().Equal("b");
        nas[1].WrittenBy.Should().BeEmpty();
    }

    [Fact]
    public void WithoutRules_ThereAreNoPanels()
    {
        _landscape().Panels.Should().BeEmpty();
        _landscape().Storages.Should().HaveCount(4).And.OnlyContain(s => s.Folders.Count == 0);
    }

    [Fact]
    public void WhateverTheRules_EachIsDrawnOnce()
    {
        Storage[] storages = [_pc, _nas, _onedrive, _dropbox];
        string[] paths = ["", "a", "a/b", "c"];
        var random = new Random(120);
        for (var round = 0; round < 200; round++)
        {
            var rules = Enumerable.Range(0, random.Next(1, 15)).Select(i => _rule(
                $"r{i}",
                storages[random.Next(4)], paths[random.Next(4)],
                storages[random.Next(4)], paths[random.Next(4)])).ToArray();

            var landscape = _landscape(rules);

            _drawnRules(landscape).Order().Should().Equal(rules.Select(r => r.Name).Order());
            foreach (var panel in landscape.Panels)
            {
                panel.Lines.Should().OnlyContain(l =>
                    l.Arrows.Count == l.Folders.Count - 1
                    && l.Folders.Select(f => f.Storage).SequenceEqual(panel.Storages));
            }
        }
    }
}
