using System;
using System.Threading.Tasks;
using Xunit;
using HackPDM.Tests.Mocks;

namespace HackPDM.Tests.Operations;

public class DeleteOperationsValidationTests
{
    public static TheoryData<string> Operations =>
    [
        nameof(DeleteOperations.PermanentDeleteVersionProperty),
        nameof(DeleteOperations.PermanentDeleteVersionRelationships),
        nameof(DeleteOperations.PermanentDeleteVersions),
        nameof(DeleteOperations.PermanentDeleteEntry),
        "LogicalDeleteEntries",
        "LogicalUnDeleteEntries",
    ];

    private static async Task<bool> Invoke(string operation, bool useNull, MockStatusLogger logger)
    {
        int[]? ids = useNull ? null : [];
        HpEntry[]? entries = useNull ? null : [];
        return operation switch
        {
            nameof(DeleteOperations.PermanentDeleteVersionProperty) => await DeleteOperations.PermanentDeleteVersionProperty(ids, logger),
            nameof(DeleteOperations.PermanentDeleteVersionRelationships) => await DeleteOperations.PermanentDeleteVersionRelationships(ids, logger),
            nameof(DeleteOperations.PermanentDeleteVersions) => await DeleteOperations.PermanentDeleteVersions(ids, logger),
            nameof(DeleteOperations.PermanentDeleteEntry) => await DeleteOperations.PermanentDeleteEntry(ids, logger),
            "LogicalDeleteEntries" => await DeleteOperations.SetDeletedAsync(entries, true, logger),
            "LogicalUnDeleteEntries" => await DeleteOperations.SetDeletedAsync(entries, false, logger),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task NullOrEmptyIds_ReturnsFalseImmediately(string operation)
    {
        var logger = new MockStatusLogger();

        bool resultNull = await Invoke(operation, true, logger);
        bool resultEmpty = await Invoke(operation, false, logger);

        Assert.False(resultNull);
        Assert.False(resultEmpty);
        Assert.Equal(0, logger.Count);
    }
}
