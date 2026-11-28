using System.Collections.Generic;
using FluentAssertions.Execution;
using Octopus.IntegrationTesting.SqlServer.ResetScripts;

namespace Octopus.IntegrationTesting.Tests.SqlServer.ResetScripts;

public class ResetScriptGeneratorTests
{
    [Fact]
    public void CalculateSafeDeleteOrderForTablesWithDependencies_GeneratesSafeOrder()
    {
        var table1 = new Table("dbo", "HasNoDependencies");
        var table2 = new Table("dbo", "HasOneDependency");
        var table3 = new Table("dbo", "HasOneDependency2");
        var table4 = new Table("dbo", "HasTwoDependencies");
        var table5 = new Table("dbo", "DependencyChainRoot");
        var dependencyOfItself = new Table("dbo", "HasADependencyOnItself");
        var dependencyOf2 = new Table("dbo", "IsADependencyOfOneThing");
        var dependencyOf4 = new Table("dbo", "IsADependencyOfOneThing2");
        var dependencyOf3And4 = new Table("dbo", "IsADependencyOfTwoThings");
        var dependencyOf5 = new Table("dbo", "DependencyChainLevel1");
        var dependencyOfDependencyOf5 = new Table("dbo", "DependencyChainLevel2");

        var tablesWithDependencies = new Dictionary<Table, HashSet<Table>>
        {
            [table1] = [],
            [table2] = [dependencyOf2],
            [dependencyOf2] = [],
            [table3] = [dependencyOf3And4],
            [table4] = [dependencyOf4, dependencyOf3And4],
            [dependencyOf4] = [],
            [dependencyOf3And4] = [],
            [table5] = [dependencyOf5],
            [dependencyOf5] = [dependencyOfDependencyOf5],
            [dependencyOfDependencyOf5] = [],

            // This is possible if a table has a FK to itself i.e. one row can reference another row in the same table
            [dependencyOfItself] = [dependencyOfItself],
        };

        // The order should never matter. The important part is the order of each table relative to each other,
        // therefore the assertions should always pass. To increase confidence, we can repeat the test with 100
        // different random orders (with an arbitrarily chosen seed just to keep the test deterministic).
        var random = new Random(6080589);
        var keyValuePairArray = tablesWithDependencies.ToArray();

        for (var i = 1; i <= 100; ++i)
        {
            random.Shuffle(keyValuePairArray);
            var tablesWithDependenciesShuffled = keyValuePairArray
                .ToDictionary(kv => kv.Key, kv => kv.Value.ToHashSet());

            var safeOrder = ResetScriptGenerator.CalculateSafeDeleteOrderForTablesWithDependencies(tablesWithDependenciesShuffled);

            // Make sure every dependency comes before anything that depends on it
            using (new AssertionScope($"Iteration {i}"))
            {
                safeOrder.Should().Contain(table1).And.Contain(dependencyOfItself);

                safeOrder.Should()
                    .ContainInOrder(dependencyOf2, table2);

                safeOrder.Should()
                    .ContainInOrder(dependencyOf3And4, table3);

                safeOrder.Should()
                    .ContainInOrder(dependencyOf3And4, table4);

                safeOrder.Should()
                    .ContainInOrder(dependencyOf4, table4);

                safeOrder.Should()
                    .ContainInOrder(dependencyOfDependencyOf5, dependencyOf5, table5);
            }
        }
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
}
