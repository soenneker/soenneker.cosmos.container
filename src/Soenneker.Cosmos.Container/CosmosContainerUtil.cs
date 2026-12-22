using System.Collections.Generic;
using System;
using System.Text;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Soenneker.Cosmos.Client.Abstract;
using Soenneker.Cosmos.Container.Abstract;
using Soenneker.Cosmos.Container.Dtos;
using Soenneker.Cosmos.Container.Setup.Abstract;
using Soenneker.Cosmos.Container.Utils;
using Soenneker.Cosmos.Database.Abstract;
using Soenneker.Dictionaries.SingletonKeys;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Hashing.Sha256;

namespace Soenneker.Cosmos.Container;

public sealed class CosmosContainerUtil : ICosmosContainerUtil
{
    private static readonly Action<ILogger, string, string, Exception?> _logDeletingContainer =
        LoggerMessage.Define<string, string>(LogLevel.Critical, default,
            "Deleting container {container} in {database}! ...");

    private static readonly Action<ILogger, string, string, Exception?> _logDeletedContainer =
        LoggerMessage.Define<string, string>(LogLevel.Warning, default,
            "Finished deleting container {container} in {database}");

    private static readonly Sha256HashingUtil _sha256 = new();

    private readonly ILogger<CosmosContainerUtil> _logger;
    private readonly ICosmosDatabaseUtil _databaseUtil;
    private readonly ICosmosClientUtil _cosmosClientUtil;
    private readonly ICosmosContainerSetupUtil _cosmosContainerSetupUtil;

    private readonly bool _ensureContainerOnFirstUse;

    private readonly string _defaultEndpoint;
    private readonly string _defaultAccountKey;
    private readonly string _defaultAccountKeyHash;
    private static readonly ConditionalWeakTable<string, string> _accountKeyHashes = new();
    private readonly string _defaultDatabaseName;

    // 🔑 VALUE-TYPE KEY — no allocations per lookup
    private readonly SingletonKeyDictionary<CosmosContainerKey, Microsoft.Azure.Cosmos.Container, CosmosContainerArgs> _containers;

    public CosmosContainerUtil(IConfiguration config, ILogger<CosmosContainerUtil> logger, ICosmosClientUtil cosmosClientUtil,
        ICosmosContainerSetupUtil cosmosContainerSetupUtil, ICosmosDatabaseUtil databaseUtil)
    {
        _logger = logger;
        _databaseUtil = databaseUtil;
        _cosmosClientUtil = cosmosClientUtil;
        _cosmosContainerSetupUtil = cosmosContainerSetupUtil;

        _ensureContainerOnFirstUse = config.GetValue("Azure:Cosmos:EnsureContainerOnFirstUse", true);

        _defaultEndpoint = config.GetStringStrict("Azure:Cosmos:Endpoint");
        _defaultAccountKey = config.GetStringStrict("Azure:Cosmos:AccountKey");
        _defaultAccountKeyHash = GetAccountKeyHash(_defaultAccountKey);
        _defaultDatabaseName = config.GetStringStrict("Azure:Cosmos:DatabaseName");

        // method group → no closure
        _containers = new SingletonKeyDictionary<CosmosContainerKey, Microsoft.Azure.Cosmos.Container, CosmosContainerArgs>(CreateContainer);
    }

    private async ValueTask<Microsoft.Azure.Cosmos.Container> CreateContainer(CosmosContainerKey key, CosmosContainerArgs args,
        CancellationToken cancellationToken)
    {
        CosmosClient client = await _cosmosClientUtil.Get(args.Endpoint, args.AccountKey, cancellationToken)
                                                     .NoSync();

        if (_ensureContainerOnFirstUse)
        {
            await _cosmosContainerSetupUtil.Ensure(args.Endpoint, args.AccountKey, args.DatabaseName, args.ContainerName, cancellationToken)
                                           .NoSync();
        }

        return client.GetContainer(args.DatabaseName, args.ContainerName);
    }

    public ValueTask<Microsoft.Azure.Cosmos.Container> Get(string endpoint, string accountKey, string databaseName, string containerName,
        CancellationToken cancellationToken = default)
    {
        CosmosContainerKey key = GetKey(endpoint, accountKey, databaseName, containerName);
        var args = new CosmosContainerArgs(endpoint, accountKey, databaseName, containerName);

        return _containers.Get(key, args, cancellationToken);
    }

    public ValueTask<Microsoft.Azure.Cosmos.Container> Get(string containerName, CancellationToken cancellationToken = default)
    {
        return Get(_defaultEndpoint, _defaultAccountKey, _defaultDatabaseName, containerName, cancellationToken);
    }

    public async ValueTask Delete(string endpoint, string accountKey, string databaseName, string containerName, CancellationToken cancellationToken = default)
    {
        _logDeletingContainer(_logger, containerName, databaseName, null);

        CosmosContainerKey key = GetKey(endpoint, accountKey, databaseName, containerName);
        var args = new CosmosContainerArgs(endpoint, accountKey, databaseName, containerName);

        Microsoft.Azure.Cosmos.Container container = await _containers.Get(key, args, cancellationToken)
                                                                      .NoSync();

        await container.DeleteContainerAsync(cancellationToken: cancellationToken)
                       .NoSync();
        await _containers.Remove(key, cancellationToken)
                         .NoSync();

        _logDeletedContainer(_logger, containerName, databaseName, null);
    }

    public ValueTask Delete(string containerName, CancellationToken cancellationToken = default)
    {
        return Delete(_defaultEndpoint, _defaultAccountKey, _defaultDatabaseName, containerName, cancellationToken);
    }

    public ValueTask<IReadOnlyList<ContainerProperties>> GetAll(CancellationToken cancellationToken = default)
    {
        return GetAll(_defaultEndpoint, _defaultAccountKey, _defaultDatabaseName, cancellationToken);
    }

    public async ValueTask<IReadOnlyList<ContainerProperties>> GetAll(string endpoint, string accountKey, string databaseName,
        CancellationToken cancellationToken = default)
    {
        Microsoft.Azure.Cosmos.Database database = await _databaseUtil.Get(endpoint, accountKey, databaseName, cancellationToken)
                                                                      .NoSync();

        var containers = new List<ContainerProperties>();
        using FeedIterator<ContainerProperties> iterator = database.GetContainerQueryIterator<ContainerProperties>();

        while (iterator.HasMoreResults)
        {
            FeedResponse<ContainerProperties> page = await iterator.ReadNextAsync(cancellationToken).NoSync();
            containers.EnsureCapacity(containers.Count + page.Count);
            containers.AddRange(page.Resource);
        }

        return containers;
    }

    public ValueTask DeleteAll(CancellationToken cancellationToken = default)
    {
        return DeleteAll(_defaultEndpoint, _defaultAccountKey, _defaultDatabaseName, cancellationToken);
    }

    public async ValueTask DeleteAll(string endpoint, string accountKey, string databaseName, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ContainerProperties> containers = await GetAll(endpoint, accountKey, databaseName, cancellationToken)
            .NoSync();

        foreach (ContainerProperties props in containers)
        {
            await Delete(endpoint, accountKey, databaseName, props.Id, cancellationToken)
                .NoSync();
        }
    }

    private CosmosContainerKey GetKey(string endpoint, string accountKey, string databaseName, string containerName)
    {
        return new CosmosContainerKey(endpoint, databaseName, containerName)
        {
            AccountKeyHash = accountKey == _defaultAccountKey ? _defaultAccountKeyHash : _accountKeyHashes.GetValue(accountKey, GetAccountKeyHash)
        };
    }

    private static string GetAccountKeyHash(string accountKey)
    {
        int byteCount = Encoding.UTF8.GetByteCount(accountKey);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 256 ? stackalloc byte[byteCount] : (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            Encoding.UTF8.GetBytes(accountKey, utf8);
            Span<byte> hash = stackalloc byte[32];
            _sha256.TryHash(utf8, hash, out _);
            return Convert.ToHexString(hash);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public void Dispose() => _containers.Dispose();

    public ValueTask DisposeAsync() => _containers.DisposeAsync();
}
