using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HackPDM.Tests.Characterization;
using HackPDM.Tests.Mocks;
using Xunit;
using static HackPDM.Tests.Operations.JsonRpc;

namespace HackPDM.Tests.Operations;

public class DeleteOperationsValidationTests
{
    public static TheoryData<string> Operations =>
    [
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

[Collection(SharedStateCollection.Name)]
public sealed class PdmDeleteOperationsValidationTests
{
    [Fact]
    public async Task PermanentDeleteEntry_WhenServerRefuses_LogsErrorAndReturnsFalse()
    {
        await using MockOdooServer server = new(call =>
        {
            if (call.Model == HpEntry.ModelName && call.ModelMethod == "permanent_delete")
                return new MockHttpResponse(200, "OK", JsonRpcErrorBody("AccessError", "Admin rights required."));
            return false;
        });

        using ScopedOdooEnvironment env = new(server.BaseUrl);
        MockStatusLogger logger = new();

        bool result = await DeleteOperations.PermanentDeleteEntry([101, 102], logger);

        Assert.False(result);
        Assert.True(logger.HasMessageContaining("Admin rights required"));
    }

    [Fact]
    public async Task SetDeletedAsync_WhenBatchFails_FallsBackPerEntryAndSetsLastErrorOnlyOnFailures()
    {
        await using MockOdooServer server = new(call =>
        {
            if (call.Model == HpEntry.ModelName && call.ModelMethod == "write")
            {
                int[] ids = [.. call.Args[5].EnumerateArray().Select(e => e.GetInt32())];
                if (ids.Length > 1 || ids.Contains(202))
                    return new MockHttpResponse(200, "OK", JsonRpcErrorBody("UserError", "Directory has been deleted."));
                return true;
            }
            return false;
        });

        using ScopedOdooEnvironment env = new(server.BaseUrl);
        MockStatusLogger logger = new();
        HpEntry okEntry = new() { id = 201, name = "ok.txt", deleted = true };
        HpEntry badEntry = new() { id = 202, name = "orphaned.txt", deleted = true };

        bool result = await DeleteOperations.SetDeletedAsync([okEntry, badEntry], deleted: false, logger);

        Assert.False(result);
        Assert.False(okEntry.deleted);
        Assert.Null(okEntry.LastError);
        Assert.True(badEntry.deleted);
        Assert.Contains("Directory has been deleted", badEntry.LastError);
        Assert.True(logger.HasMessageContaining("orphaned.txt"));
    }

    [Fact]
    public async Task SetDeletedAsync_EntriesWithoutPositiveIds_ReturnsTrueWithoutRpc()
    {
        await using MockOdooServer server = new(_ => throw new InvalidOperationException("No RPC expected"));
        using ScopedOdooEnvironment env = new(server.BaseUrl);
        MockStatusLogger logger = new();

        bool result = await DeleteOperations.SetDeletedAsync([new HpEntry { id = 0, name = "local.txt" }, new HpEntry { id = null, name = "untracked.txt" }], deleted: true, logger);

        Assert.True(result);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task SetDeletedAsync_RespectsCancellationTokenDuringBatchFallback()
    {
        using CancellationTokenSource cts = new();
        await using MockOdooServer server = new(call =>
        {
            if (call.Model == HpEntry.ModelName && call.ModelMethod == "write")
            {
                cts.Cancel();
                return new MockHttpResponse(200, "OK", JsonRpcErrorBody("UserError", "batch failed"));
            }
            return false;
        });

        using ScopedOdooEnvironment env = new(server.BaseUrl);
        HpEntry[] entries = [new HpEntry { id = 1, name = "a.txt" }, new HpEntry { id = 2, name = "b.txt" }];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DeleteOperations.SetDeletedAsync(entries, deleted: true, token: cts.Token));
    }
}
