using System.Collections.Generic;
using Octopus.IntegrationTesting.SqlServer.ResetScripts;

namespace Octopus.IntegrationTesting.Tests.SqlServer.ResetScripts;

public class ResetScriptGeneratorTests
{
    [Fact]
    public void CalculateSafeDeleteOrderForTablesWithDependencies_DeletesEachTableAfterEverythingReferringToIt()
    {
        var unreferenced = new Table("dbo", "Unreferenced");
        var referencedOnce = new Table("dbo", "ReferencedOnce");
        var referrerOfOne = new Table("dbo", "ReferrerOfOne");
        var referencedTwice = new Table("dbo", "ReferencedTwice");
        var referrerOfTwo = new Table("dbo", "ReferrerOfTwo");
        var sharedReferrer = new Table("dbo", "SharedReferrer");
        var chainRoot = new Table("dbo", "ChainRoot");
        var chainMiddle = new Table("dbo", "ChainMiddle");
        var chainLeaf = new Table("dbo", "ChainLeaf");

        var safeOrder = ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(Graph(
            (unreferenced, []),
            (referencedOnce, [referrerOfOne]),
            (referrerOfOne, []),
            (referencedTwice, [referrerOfTwo, sharedReferrer]),
            (referrerOfTwo, []),
            (sharedReferrer, []),
            (chainRoot, [chainMiddle]),
            (chainMiddle, [chainLeaf]),
            (chainLeaf, [])));

        safeOrder.Should().HaveCount(9).And.Contain(unreferenced);
        safeOrder.Should().ContainInOrder(referrerOfOne, referencedOnce);
        safeOrder.Should().ContainInOrder(referrerOfTwo, referencedTwice);
        safeOrder.Should().ContainInOrder(sharedReferrer, referencedTwice);
        safeOrder.Should().ContainInOrder(chainLeaf, chainMiddle, chainRoot);
    }

    [Fact]
    public void CalculateSafeDeleteOrderForTablesWithDependencies_OutputsTheSameOrderRegardlessOfInputOrder()
    {
        // The two Alpha tables only differ by schema, so this validates schema is taken into account for the stable ordering
        var otherAlpha = new Table("other", "Alpha");

        (Table, Table[])[] tables =
        [
            (new Table("dbo", "Alpha"), []),
            (new Table("dbo", "Beta"), []),
            (otherAlpha, []),
            (new Table("dbo", "Zulu"), [otherAlpha]),
        ];

        var forwards = ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(Graph(tables));
        var backwards = ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(Graph([.. Enumerable.Reverse(tables)]));

        forwards.Should().Equal(backwards);
    }

    [Fact]
    public void CalculateSafeDeleteOrderForTablesWithDependencies_GivenASelfReferencingTableIsAlsoReferencedByAnotherTable_DeletesTheOtherTableFirst()
    {
        var selfReferencing = new Table("dbo", "SelfReferencing");
        var referrer = new Table("dbo", "Referrer");

        var safeOrder = ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(Graph(
            (selfReferencing, [selfReferencing, referrer]),
            (referrer, [])));

        safeOrder.Should().Equal(referrer, selfReferencing);
    }

    /// <summary>Support for circular references hasn't been implemented</summary>
    [Fact]
    public void CalculateSafeDeleteOrderForTablesWithDependencies_WhenTablesReferToEachOther_Throws()
    {
        var first = new Table("dbo", "First");
        var second = new Table("dbo", "Second");

        var calculate = () => ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(Graph(
            (first, [second]),
            (second, [first])));

        calculate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void BuildDependencyGraph_WhenATableIsOnlyReferencedByItself_StillIncludesIt()
    {
        var selfReferencing = new Table("dbo", "SelfReferencing");
        var unreferenced = new Table("dbo", "Unreferenced");

        // The dependency query returns one row per foreign key referring to a table; a self-referencing table's
        // only row names itself as the dependency
        var graph = ResetScriptGenerator.BuildDependencyGraph([(selfReferencing, selfReferencing), (unreferenced, null)]);

        ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(graph)
            .Should().BeEquivalentTo([selfReferencing, unreferenced]);
    }

    static IReadOnlyDictionary<Table, IReadOnlySet<Table>> Graph(params (Table Table, Table[] Dependencies)[] tables)
        => tables.ToDictionary(t => t.Table, t => (IReadOnlySet<Table>)t.Dependencies.ToHashSet());
}
