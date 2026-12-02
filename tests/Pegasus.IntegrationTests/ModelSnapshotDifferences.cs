using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Says what differs between the hand-edited model snapshot and the model the
/// context builds, so a failed <c>HasPendingModelChanges</c> check names the
/// table, column, index or constraint instead of only failing. It compares the
/// two the way EF's own pending-changes check does, and lists the migration
/// operations that would close the gap.
/// </summary>
internal static class ModelSnapshotDifferences
{
    /// <summary>One line for every operation a new migration would hold, or a note that there are none.</summary>
    public static string Describe(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var snapshotModel = context.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
        if (snapshotModel is IMutableModel mutable)
        {
            snapshotModel = mutable.FinalizeModel();
        }

        if (snapshotModel is not null)
        {
            snapshotModel = context.GetService<IModelRuntimeInitializer>().Initialize(snapshotModel);
        }

        var contextModel = context.GetService<IDesignTimeModel>().Model;
        var operations = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(snapshotModel?.GetRelationalModel(), contextModel.GetRelationalModel());
        if (operations.Count == 0)
        {
            return "The model snapshot and the context's model have no differences.";
        }

        var lines = operations.Select(operation =>
        {
            var facts = operation.GetType().GetProperties()
                .Where(property => property.GetIndexParameters().Length == 0
                    && (property.PropertyType == typeof(string) || property.PropertyType == typeof(bool)
                        || property.PropertyType == typeof(int) || property.PropertyType == typeof(long)))
                .Select(property => (property.Name, Value: property.GetValue(operation)))
                .Where(fact => fact.Value is not null)
                .Select(fact => fact.Name + "=" + Convert.ToString(fact.Value, CultureInfo.InvariantCulture));
            return operation.GetType().Name + " " + string.Join(", ", facts);
        });
        return "The model snapshot differs from the context's model. A migration would hold:"
            + Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    /// <summary>The assertion both checks make: no pending model changes, and the differences on failure.</summary>
    public static void AssertNone(DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var pending = context.Database.HasPendingModelChanges();
        Assert.False(pending, pending ? Describe(context) : string.Empty);
    }
}
