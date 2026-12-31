namespace XrmTools.Cli.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using XrmTools.CodeGeneration;
using XrmTools.Connections;
using XrmTools.Environments;
using XrmTools.Runtime.Metadata;

[CollectionDefinition("Generation metadata performance", DisableParallelization = true)]
public sealed class GenerationMetadataPerformanceCollection
{
    public const string Name = "Generation metadata performance";
}

[Collection(GenerationMetadataPerformanceCollection.Name)]
public sealed class GenerationMetadataPerformanceTests
{
    private static readonly EnvironmentProfile Profile = new("Synthetic metadata", new("https://metadata.crm.dynamics.com/"));
    private const int Samples = 3;
    private const int RequestsPerEntity = 6;

    [Fact]
    public async Task RequestScopeBoundsNestedRequestsAndReusesConcurrentEquivalentLoads()
    {
        string[] entities = ["account", "contact", "xrmt_equipment", "xrmt_rentalline"];
        var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(12));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        var requirements = BuildRequirements(entities);
        using var requestScope = session.BeginRequestConcurrencyScope(2, CancellationToken.None);

        var concurrentSnapshots = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => GenerationMetadataLoader.LoadAsync(session, requirements)));

        Assert.All(concurrentSnapshots, snapshot => Assert.Equal(entities.Length, snapshot.Entities.Count));
        Assert.Equal(entities.Length * RequestsPerEntity, sender.RequestCount);
        Assert.InRange(sender.PeakConcurrentRequests, 2, 2);

        int requests = sender.RequestCount;
        var cached = await GenerationMetadataLoader.LoadAsync(session, requirements);
        Assert.Equal(entities.Length, cached.Entities.Count);
        Assert.Equal(requests, sender.RequestCount);
    }

    [Fact]
    public async Task CancellingQueuedRequestsReleasesTheActiveRequestPermit()
    {
        var sender = new SyntheticRequestSender(TimeSpan.FromSeconds(1));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        using var requestScope = session.BeginRequestConcurrencyScope(1, cancellation.Token);
        var requirements = BuildRequirements(["account", "contact"]);

        var loading = GenerationMetadataLoader.LoadAsync(session, requirements, cancellation.Token);
        await sender.FirstRequestStarted.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.Equal(1, sender.RequestCount);
        Assert.Equal(1, sender.PeakConcurrentRequests);
    }

    [Fact]
    public async Task NestedSpecializedRequestsCompleteWithASingleRequestPermit()
    {
        var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(12));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        using var requestScope = session.BeginRequestConcurrencyScope(1, CancellationToken.None);

        var snapshot = await GenerationMetadataLoader.LoadAsync(session,
            BuildRequirements(["account"])).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(snapshot.Entities);
        Assert.Equal(RequestsPerEntity, sender.RequestCount);
        Assert.Equal(1, sender.PeakConcurrentRequests);
    }

    [Fact]
    public async Task FailedRequestReleasesPermitAndFaultedCacheEntryCanBeRetried()
    {
        var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(12));
        sender.FailNext("EntityDefinitions(LogicalName='account')");
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        using var requestScope = session.BeginRequestConcurrencyScope(2, CancellationToken.None);
        var requirements = BuildRequirements(["account"]);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            GenerationMetadataLoader.LoadAsync(session, requirements));
        int failedRequestCount = sender.RequestCount;

        var snapshot = await GenerationMetadataLoader.LoadAsync(session, requirements);
        Assert.Single(snapshot.Entities);
        Assert.Equal(failedRequestCount + RequestsPerEntity, sender.RequestCount);
        Assert.InRange(sender.PeakConcurrentRequests, 1, 2);
    }

    [Fact]
    public async Task IndependentOperationsDoNotShareTheirRequestLimit()
    {
        var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(30));
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);

        async Task<GenerationMetadataSnapshot> LoadOneAsync(string table)
        {
            var operationSession = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
            using var requestScope = operationSession.BeginRequestConcurrencyScope(1, CancellationToken.None);
            return await GenerationMetadataLoader.LoadAsync(operationSession,
                BuildRequirements([table])).ConfigureAwait(false);
        }

        var snapshots = await Task.WhenAll(LoadOneAsync("account"), LoadOneAsync("contact"));

        Assert.All(snapshots, snapshot => Assert.Single(snapshot.Entities));
        Assert.Equal(2 * RequestsPerEntity, sender.RequestCount);
        Assert.Equal(2, sender.PeakConcurrentRequests);
    }

    [Fact]
    public async Task NaturalDopHintLowersTheRequestLimitWithoutAProbe()
    {
        var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(100), dopHint: 2);
        var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
        using var requestScope = session.BeginRequestConcurrencyScope(4, CancellationToken.None);

        var snapshot = await GenerationMetadataLoader.LoadAsync(session,
            BuildRequirements(["account", "contact", "xrmt_equipment", "xrmt_rentalline"]));

        Assert.Equal(4, snapshot.Entities.Count);
        Assert.Equal(4 * RequestsPerEntity, sender.RequestCount);
        Assert.Equal(4, sender.PeakConcurrentRequests);
        Assert.InRange(sender.PeakRequestsStartedAfterHint, 1, 2);
    }

    [Fact]
    public async Task SmallAndLargerProjectsReportRequestBoundsAtRepresentativeLatencies()
    {
        string[] small =
        [
            "account", "contact", "xrmt_equipmentcategory", "xrmt_location",
            "xrmt_equipment", "xrmt_tag", "xrmt_rental", "xrmt_rentalline"
        ];
        string[] large = small.Concat(
            Enumerable.Range(0, 24).Select(index => $"xrmt_extension{index:D2}")).ToArray();

        foreach (var latency in new[] { 12, 50, 200 })
        {
            foreach (var (name, entities) in new[] { ("small", small), ("large", large) })
            {
                await MeasureProjectAsync(name, entities, latency, limit: 4, dopHint: null);
                await MeasureProjectAsync(name, entities, latency, limit: 16, dopHint: null);
                await MeasureProjectAsync(name, entities, latency, limit: 16, dopHint: 8);
            }
        }
    }

    private static async Task MeasureProjectAsync(string name, string[] entities, int latency, int limit, int? dopHint)
    {
        var requirements = BuildRequirements(entities);
        var coldMilliseconds = new double[Samples];
        var coldAllocatedBytes = new long[Samples];
        var warmMilliseconds = new double[Samples];
        var warmAllocatedBytes = new long[Samples];
        var requestCounts = new int[Samples];
        var peakConcurrent = new int[Samples];
        var peakStartedAfterHint = new int[Samples];
        var requestTargetBytes = new long[Samples];
        var responseBodyBytes = new long[Samples];

        for (int sample = 0; sample < Samples; sample++)
        {
            var sender = new SyntheticRequestSender(TimeSpan.FromMilliseconds(latency), dopHint);
            var session = new DataverseMetadataSession(Profile, sender, CancellationToken.None);
            using (session.BeginRequestConcurrencyScope(limit, CancellationToken.None))
            {
                long allocatedBefore = GC.GetTotalAllocatedBytes(true);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var snapshot = await GenerationMetadataLoader.LoadAsync(session, requirements);
                watch.Stop();
                coldMilliseconds[sample] = watch.Elapsed.TotalMilliseconds;
                coldAllocatedBytes[sample] = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                Assert.Equal(entities.Length, snapshot.Entities.Count);
                Assert.Single(snapshot.SharedGlobalChoices);
                Assert.Equal(entities.Length * RequestsPerEntity, sender.RequestCount);
                Assert.InRange(sender.PeakConcurrentRequests, 1, limit);
                if (dopHint is { } activeHint)
                    Assert.InRange(sender.PeakRequestsStartedAfterHint, 1, activeHint);
                requestCounts[sample] = sender.RequestCount;
                peakConcurrent[sample] = sender.PeakConcurrentRequests;
                peakStartedAfterHint[sample] = sender.PeakRequestsStartedAfterHint;
                requestTargetBytes[sample] = sender.RequestTargetBytes;
                responseBodyBytes[sample] = sender.ResponseBodyBytes;

                allocatedBefore = GC.GetTotalAllocatedBytes(true);
                watch.Restart();
                var cached = await GenerationMetadataLoader.LoadAsync(session, requirements);
                watch.Stop();
                warmMilliseconds[sample] = watch.Elapsed.TotalMilliseconds;
                warmAllocatedBytes[sample] = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
                Assert.Equal(entities.Length, cached.Entities.Count);
                Assert.Equal(requestCounts[sample], sender.RequestCount);
                Assert.Equal(requestTargetBytes[sample], sender.RequestTargetBytes);
                Assert.Equal(responseBodyBytes[sample], sender.ResponseBodyBytes);
            }
        }

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"G3A.1 {name} project ({entities.Length} tables), {latency} ms simulated latency, " +
            $"request cap {limit}{(dopHint is { } hint ? $", x-ms-dop-hint {hint}" : "")}: " +
            $"{Percentile(requestCounts, 0.50)} GET/op; peak {Percentile(peakConcurrent, 0.50)} p50/" +
            $"{peakConcurrent.Max()} max; target bytes {Percentile(requestTargetBytes, 0.50):N0}; " +
            $"{(dopHint is null ? "" : $"post-hint-start peak {Percentile(peakStartedAfterHint, 0.50)}; ")}" +
            $"JSON bytes {Percentile(responseBodyBytes, 0.50):N0}; cold {Percentile(coldMilliseconds, 0.50):F1}/" +
            $"{Percentile(coldMilliseconds, 0.95):F1} ms p50/p95, allocations {Percentile(coldAllocatedBytes, 0.50):N0} B; " +
            $"warm {Percentile(warmMilliseconds, 0.50):F2} ms p50, allocations {Percentile(warmAllocatedBytes, 0.50):N0} B; " +
            $"shared-global-choice reuse model: +1 GET, ~{SyntheticRequestSender.SharedChoiceReusePayloadSavingsBytes(entities.Length):N0} fewer JSON B.");
    }

    private static GenerationMetadataRequirements BuildRequirements(string[] entities)
    {
        var namesOnly = entities.Select(entity => new GenerationEntityMetadataRequirement(entity,
            DataverseTableFields.None, DataverseAttributeFields.LogicalName, ["name"]));
        var overlapping = entities.Where((_, index) => index % 2 == 0).Select(entity =>
            new GenerationEntityMetadataRequirement(entity, DataverseTableFields.None,
                DataverseAttributeFields.Description, ["xrmt_condition"]));
        var allAttributes = entities.Select(entity => new GenerationEntityMetadataRequirement(entity,
            DataverseTableFields.None, DataverseAttributeFields.DisplayName));
        return GenerationMetadataRequirements.Merge(
        [
            new(namesOnly),
            new(overlapping),
            new(allAttributes)
        ]);
    }

    private static double Percentile(double[] values, double percentile)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
    }

    private static long Percentile(long[] values, double percentile)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
    }

    private static int Percentile(int[] values, double percentile)
    {
        var ordered = values.Order().ToArray();
        return ordered[(int)Math.Ceiling(percentile * ordered.Length) - 1];
    }

    private sealed class SyntheticRequestSender(TimeSpan latency, int? dopHint = null) : IDataverseRequestSender
    {
        private static readonly int FullGlobalChoiceBytes = Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(Choice("xrmt_conditiongrade", isGlobal: true, optionCount: 5)));
        private static readonly int GlobalChoiceReferenceBytes = Encoding.UTF8.GetByteCount(
            JsonSerializer.Serialize(new { Name = "xrmt_conditiongrade", IsGlobal = true, OptionSetType = "Picklist" }));

        private readonly TaskCompletionSource firstRequestStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requestCount;
        private int activeRequests;
        private int peakConcurrentRequests;
        private int dopHintObserved;
        private int activeRequestsStartedAfterHint;
        private int peakRequestsStartedAfterHint;
        private long requestTargetBytes;
        private long responseBodyBytes;
        private string? failPathOnce;

        public static int SharedChoiceReusePayloadSavingsBytes(int references) =>
            references * FullGlobalChoiceBytes -
            (references * GlobalChoiceReferenceBytes + FullGlobalChoiceBytes);

        public int RequestCount => Volatile.Read(ref requestCount);
        public int PeakConcurrentRequests => Volatile.Read(ref peakConcurrentRequests);
        public int PeakRequestsStartedAfterHint => Volatile.Read(ref peakRequestsStartedAfterHint);
        public long RequestTargetBytes => Interlocked.Read(ref requestTargetBytes);
        public long ResponseBodyBytes => Interlocked.Read(ref responseBodyBytes);
        public Task FirstRequestStarted => firstRequestStarted.Task;

        public void FailNext(string path) => Volatile.Write(ref failPathOnce, path);

        public Task<string> GetAccessTokenAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult("synthetic-token");

        public Task<AccessTokenLease> GetTokenLeaseAsync(EnvironmentProfile profile, CancellationToken cancellationToken) =>
            Task.FromResult(new AccessTokenLease("synthetic-token", DateTimeOffset.UtcNow.AddHours(1))
                { Principal = "synthetic-principal" });

        public async Task<HttpResponseMessage> SendAsync(EnvironmentProfile profile, HttpRequestMessage request,
            CancellationToken cancellationToken, string? expectedPrincipal = null, Func<Task>? readyToSend = null)
        {
            if (readyToSend is not null)
                await readyToSend().ConfigureAwait(false);

            bool startedAfterHint = Volatile.Read(ref dopHintObserved) != 0;
            int active = Interlocked.Increment(ref activeRequests);
            UpdateMaximum(ref peakConcurrentRequests, active);
            if (startedAfterHint)
                UpdateMaximum(ref peakRequestsStartedAfterHint,
                    Interlocked.Increment(ref activeRequestsStartedAfterHint));
            Interlocked.Increment(ref requestCount);
            Interlocked.Add(ref requestTargetBytes, Encoding.UTF8.GetByteCount(request.RequestUri!.OriginalString));
            firstRequestStarted.TrySetResult();
            bool handedOff = false;
            try
            {
                await Task.Delay(latency, cancellationToken).ConfigureAwait(false);
                var path = Uri.UnescapeDataString(request.RequestUri.OriginalString);
                var failurePath = Volatile.Read(ref failPathOnce);
                if (failurePath is not null && path.Contains(failurePath, StringComparison.Ordinal) &&
                    ReferenceEquals(Interlocked.CompareExchange(ref failPathOnce, null, failurePath), failurePath))
                    throw new HttpRequestException("Synthetic request failure.");

                string payload = GetPayload(path);
                var bytes = Encoding.UTF8.GetBytes(payload);
                Interlocked.Add(ref responseBodyBytes, bytes.Length);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ReleasingContent(bytes, () => ReleaseRequest(startedAfterHint))
                };
                if (dopHint is { } hint)
                {
                    Interlocked.Exchange(ref dopHintObserved, 1);
                    response.Headers.TryAddWithoutValidation("x-ms-dop-hint",
                        hint.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                handedOff = true;
                return response;
            }
            finally
            {
                if (!handedOff)
                    ReleaseRequest(startedAfterHint);
            }
        }

        private void ReleaseRequest(bool startedAfterHint)
        {
            Interlocked.Decrement(ref activeRequests);
            if (startedAfterHint)
                Interlocked.Decrement(ref activeRequestsStartedAfterHint);
        }

        private static string GetPayload(string path)
        {
            if (path.Contains("StringAttributeMetadata", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new
                {
                    value = new[] { new { LogicalName = "name", MaxLength = 100 } }
                        .Concat(Enumerable.Range(0, 12).Select(index =>
                            new { LogicalName = $"xrmt_text{index:D2}", MaxLength = 100 }))
                        .ToArray()
                });
            if (path.Contains("MemoAttributeMetadata", StringComparison.Ordinal))
                return """{"value":[{"LogicalName":"xrmt_notes","MaxLength":4000}]}""";
            if (path.Contains("LookupAttributeMetadata", StringComparison.Ordinal))
                return """
                    {"value":[{"LogicalName":"xrmt_customerid","Targets":["account","contact"]},
                    {"LogicalName":"xrmt_lookupid","Targets":["xrmt_location"]}]}
                    """;
            if (path.Contains("MultiSelectPicklistAttributeMetadata", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new
                {
                    value = new[]
                    {
                        new
                        {
                            LogicalName = "xrmt_requirements",
                            OptionSet = Choice("xrmt_requirements", isGlobal: false, optionCount: 4)
                        }
                    }
                });
            if (path.Contains("PicklistAttributeMetadata", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new
                {
                    value = new[]
                    {
                        new
                        {
                            LogicalName = "xrmt_condition",
                            GlobalOptionSet = Choice("xrmt_conditiongrade", isGlobal: true, optionCount: 5)
                        }
                    }
                });
            return TablePayload(ReadLogicalName(path));
        }

        private static object Choice(string name, bool isGlobal, int optionCount) => new
        {
            Name = name,
            IsGlobal = isGlobal,
            OptionSetType = "Picklist",
            DisplayName = Label(name),
            Description = Label("Representative choice metadata " + name),
            Options = Enumerable.Range(0, optionCount).Select(value => new
            {
                Value = 128810000 + value,
                Label = Label("Choice " + value),
                Description = Label("Description " + value)
            }).ToArray()
        };

        private static object Label(string value) => new
        {
            UserLocalizedLabel = new { LanguageCode = 1033, Label = value },
            LocalizedLabels = new[] { new { LanguageCode = 1033, Label = value } }
        };

        private static string TablePayload(string logicalName)
        {
            var primaryName = logicalName == "contact" ? "fullname" : "name";
            var attributes = new List<object>
            {
                Column(logicalName + "id", "Uniqueidentifier", primaryId: true),
                Column(primaryName, "String", primaryName: true),
                Column("xrmt_notes", "Memo"),
                Column("xrmt_customerid", "Customer"),
                Column("xrmt_lookupid", "Lookup"),
                Column("xrmt_condition", "Picklist"),
                Column("xrmt_requirements", "MultiSelectPicklist")
            };
            for (int index = 0; index < 12; index++)
                attributes.Add(Column($"xrmt_text{index:D2}", "String"));

            return JsonSerializer.Serialize(new
            {
                LogicalName = logicalName,
                SchemaName = SchemaName(logicalName),
                EntitySetName = logicalName + "s",
                PrimaryIdAttribute = logicalName + "id",
                PrimaryNameAttribute = primaryName,
                LogicalCollectionName = logicalName + "es",
                Attributes = attributes
            });
        }

        private static object Column(string logicalName, string type, bool primaryId = false, bool primaryName = false) => new
        {
            LogicalName = logicalName,
            SchemaName = SchemaName(logicalName),
            AttributeType = type,
            AttributeTypeName = new { Value = type + "Type" },
            DisplayName = Label(logicalName),
            Description = Label("Representative attribute metadata " + logicalName),
            IsPrimaryId = primaryId,
            IsPrimaryName = primaryName,
            IsCustomAttribute = logicalName.StartsWith("xrmt_", StringComparison.Ordinal),
            IsValidForRead = true,
            IsValidForCreate = true,
            IsValidForUpdate = true,
            IsLogical = false,
            RequiredLevel = new { Value = "None" }
        };

        private static string ReadLogicalName(string path)
        {
            const string prefix = "EntityDefinitions(LogicalName='";
            int start = path.IndexOf(prefix, StringComparison.Ordinal);
            if (start < 0) throw new InvalidOperationException("Unexpected synthetic metadata request.");
            start += prefix.Length;
            int end = path.IndexOf('\'', start);
            if (end < 0) throw new InvalidOperationException("Unexpected synthetic metadata request.");
            return path[start..end];
        }

        private static string SchemaName(string logicalName) => string.Concat(
            logicalName.Split('_').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

        private static void UpdateMaximum(ref int location, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref location)) &&
                Interlocked.CompareExchange(ref location, value, current) != current) { }
        }

        private sealed class ReleasingContent(byte[] bytes, Action release) : ByteArrayContent(bytes)
        {
            private Action? release = release;

            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally
                {
                    if (disposing)
                        Interlocked.Exchange(ref release, null)?.Invoke();
                }
            }
        }
    }
}
