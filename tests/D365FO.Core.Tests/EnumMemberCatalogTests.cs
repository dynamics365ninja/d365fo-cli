using System.Text;
using System.Text.Json.Nodes;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Validation;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>
/// Kernel enum members read through <see cref="MetadataRepository.EnumMemberNames"/> from the
/// metadata provider, with the bridge replaced by an in-memory stdio pair.
/// </summary>
public sealed class EnumMemberCatalogTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"enumcat-{Guid.NewGuid():N}.sqlite");
    private readonly MetadataRepository _repo;
    private readonly List<BridgeClient> _clients = new();
    private readonly List<string> _requested = new();
    private int _starts;

    public EnumMemberCatalogTests()
    {
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
        SqlitePool.ReleaseFor(_dbPath);
        foreach (var ext in new[] { "", "-wal", "-shm" })
        {
            var p = _dbPath + ext;
            if (File.Exists(p)) { try { File.Delete(p); } catch { } }
        }
    }

    /// <summary>
    /// A provider that knows <paramref name="enums"/> under exactly these names, any case. The
    /// members come from an AxEnum (source "bridge"), unless <paramref name="clr"/>: then they are
    /// the CLR field names the bridge falls back to (source "bridge-kernel").
    /// </summary>
    private void UseProvider(Dictionary<string, string[]> enums, StringComparer? comparer = null, bool clr = false)
        => UseBridge(name =>
        {
            var match = enums.Keys.FirstOrDefault(k => (comparer ?? StringComparer.OrdinalIgnoreCase).Equals(k, name));
            if (match is null)
                return new JsonObject { ["ok"] = false, ["error"] = "NOT_FOUND", ["message"] = "absent" };
            return new JsonObject
            {
                ["ok"] = true,
                ["kind"] = "enum",
                ["name"] = name,
                ["source"] = clr ? "bridge-kernel" : "bridge",
                ["data"] = new JsonObject
                {
                    ["Name"] = match,
                    ["EnumValues"] = new JsonArray(enums[match]
                        .Select(v => (JsonNode)new JsonObject { ["Name"] = v, ["Value"] = "0" }).ToArray()),
                },
            };
        });

    private void UseBridge(Func<string, JsonObject> answer)
        => _repo.EnumCatalogClientFactory = () =>
        {
            _starts++;
            var reader = new ReplyReader(request =>
            {
                var name = (string?)request["params"]?["name"] ?? "";
                _requested.Add(name);
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = request["id"]?.DeepClone(),
                    ["result"] = answer(name),
                };
            });
            var client = new BridgeClient(new RequestWriter(reader), reader);
            _clients.Add(client);
            return client;
        };

    [Fact]
    public void Provider_envelope_yields_member_names()
    {
        UseProvider(new() { ["NoYes"] = ["No", "Yes"] });

        Assert.Equal(new[] { "No", "Yes" }, _repo.EnumMemberNames("NoYes"));
    }

    [Fact]
    public void Known_enum_without_members_yields_empty_list()
    {
        UseProvider(new() { ["SampleEmptyEnum"] = [] });

        var members = _repo.EnumMemberNames("SampleEmptyEnum");

        Assert.NotNull(members);
        Assert.Empty(members);
    }

    [Fact]
    public void Incomplete_enum_values_leave_members_unverified()
    {
        UseBridge(_ => new JsonObject
        {
            ["ok"] = true,
            ["data"] = new JsonObject
            {
                ["Name"] = "NoYes",
                ["EnumValues"] = new JsonArray(
                    new JsonObject { ["Value"] = "0" },
                    new JsonObject { ["Name"] = "Yes", ["Value"] = "1" }),
            },
        });

        var result = ReferenceResolver.Resolve("if (NoYes::No) return;", _repo);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unverified-enum-member" && v.Identifier == "NoYes::No");
        Assert.DoesNotContain(result.Violations, v =>
            v.Kind == "unknown-enum-member" && v.Identifier == "NoYes::No");
    }

    [Fact]
    public void Timezone_members_are_checked_against_the_provider_catalog()
    {
        UseProvider(new() { ["Timezone"] = ["UTC"] });

        var result = ReferenceResolver.Resolve("if (Timezone::NotAValue) return;", _repo);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unknown-enum-member" && v.Identifier == "Timezone::NotAValue");
    }

    [Fact]
    public void A_member_missing_from_the_CLR_names_of_a_kernel_enum_is_unverified_not_wrong()
    {
        // Measured with the live bridge: the CLR enum has OptimisticLock/PessimisticLock, while
        // shipped, compiled X++ (EventJobCUDTask) writes ConcurrencyModel::Optimistic.
        UseProvider(new() { ["ConcurrencyModel"] = ["Auto", "OptimisticLock", "PessimisticLock"] }, clr: true);

        var result = ReferenceResolver.Resolve(
            "if (ConcurrencyModel::Optimistic == ConcurrencyModel::Auto) return;", _repo);

        Assert.DoesNotContain(result.Violations, v => v.Severity == "error");
        var warning = Assert.Single(result.Violations, v => v.Identifier == "ConcurrencyModel::Optimistic");
        Assert.Equal("unverified-enum-member", warning.Kind);
        Assert.Contains("OptimisticLock", warning.Detail);
    }

    [Fact]
    public void Enum_absent_from_provider_yields_null()
    {
        UseProvider(new());

        Assert.Null(_repo.EnumMemberNames("SampleMissingEnum"));
    }

    [Theory]
    [InlineData("READ_FAILED")]
    [InlineData("METADATA_UNAVAILABLE")]
    public void Provider_failure_yields_null(string error)
    {
        UseBridge(_ => new JsonObject { ["ok"] = false, ["error"] = error, ["message"] = "failed" });

        Assert.Null(_repo.EnumMemberNames("NoYes"));
    }

    [Fact]
    public void Unavailable_bridge_yields_null()
    {
        _repo.EnumCatalogClientFactory = () => { _starts++; return null; };

        Assert.Null(_repo.EnumMemberNames("NoYes"));
        Assert.Equal(1, _starts);
    }

    [Fact]
    public void Bridge_is_started_once_for_several_unindexed_enums()
    {
        UseProvider(new()
        {
            ["NoYes"] = ["No", "Yes"],
            ["SortOrder"] = ["Ascending", "Descending"],
            ["DialogButton"] = ["No", "Yes"],
        });

        var result = ReferenceResolver.Resolve("""
            if (NoYes::Yes && SortOrder::Ascending && DialogButton::No) return;
            """, _repo);

        Assert.Equal(1, _starts);
        Assert.Equal(new[] { "NoYes", "SortOrder", "DialogButton" }, _requested);
        Assert.DoesNotContain(result.Violations, v => v.Kind.EndsWith("enum-member"));
    }

    [Fact]
    public void Unavailable_provider_is_not_asked_again_and_members_stay_unverified()
    {
        UseBridge(_ => new JsonObject { ["ok"] = false, ["error"] = "METADATA_UNAVAILABLE", ["message"] = "down" });

        var result = ReferenceResolver.Resolve("""
            if (NoYes::Yes && SortOrder::Ascending && DialogButton::No) return;
            """, _repo);

        Assert.Equal(1, _starts);
        Assert.Single(_requested);
        Assert.Equal(3, result.Violations.Count(v => v.Kind == "unverified-enum-member" && v.Severity == "warning"));
    }

    [Fact]
    public void Read_failure_for_one_enum_does_not_stop_the_next()
    {
        UseBridge(name => name == "NoYes"
            ? new JsonObject { ["ok"] = false, ["error"] = "READ_FAILED", ["message"] = "failed" }
            : new JsonObject
            {
                ["ok"] = true,
                ["data"] = new JsonObject { ["Name"] = name, ["EnumValues"] = new JsonArray() },
            });

        var result = ReferenceResolver.Resolve("if (NoYes::Yes && SortOrder::Ascending) return;", _repo);

        Assert.Equal(new[] { "NoYes", "SortOrder" }, _requested);
        Assert.Contains(result.Violations, v => v.Kind == "unverified-enum-member" && v.Identifier == "NoYes::Yes");
        Assert.Contains(result.Violations, v => v.Kind == "unknown-enum-member" && v.Identifier == "SortOrder::Ascending");
    }

    [Theory]
    [InlineData("if (noyes::NotAValue || NoYes::Yes) return;")]
    [InlineData("if (NoYes::Yes || noyes::NotAValue) return;")]
    public void Kernel_enum_spelling_does_not_change_the_verdict(string code)
    {
        UseProvider(new() { ["NoYes"] = ["No", "Yes"] });

        var result = ReferenceResolver.Resolve(code, _repo);

        var violation = Assert.Single(result.Violations, v => v.Kind.EndsWith("enum-member"));
        Assert.Equal("unknown-enum-member", violation.Kind);
        Assert.Equal("error", violation.Severity);
        Assert.Equal("noyes::NotAValue", violation.Identifier);
        Assert.Single(_requested);
    }

    [Theory]
    [InlineData("if (noyes::Yes || NoYes::NotAValue) return;")]
    [InlineData("if (NoYes::NotAValue || noyes::Yes) return;")]
    public void A_miss_under_one_spelling_does_not_answer_for_another(string code)
    {
        // A provider that only knows the canonical spelling: the lowercase miss must not be
        // cached for NoYes, and a NoYes hit may answer for the lowercase spelling.
        UseProvider(new() { ["NoYes"] = ["No", "Yes"] }, StringComparer.Ordinal);

        var result = ReferenceResolver.Resolve(code, _repo);

        Assert.Contains(result.Violations, v =>
            v.Kind == "unknown-enum-member" && v.Severity == "error" && v.Identifier == "NoYes::NotAValue");
        Assert.DoesNotContain(result.Violations, v => v.Kind == "unverified-enum-member" && v.Identifier == "NoYes::NotAValue");
    }

    [Fact]
    public void Bridge_start_failure_leaves_members_unverified_and_is_not_retried()
    {
        var executable = Path.GetTempFileName();
        try
        {
            _repo.EnumCatalogClientFactory = () =>
            {
                _starts++;
                var client = new BridgeClient(new BridgeOptions { ExecutablePath = executable });
                _clients.Add(client);
                return client;
            };

            var result = ReferenceResolver.Resolve("if (NoYes::Yes && SortOrder::Ascending) return;", _repo);

            Assert.Equal(1, _starts);
            Assert.Equal(2, result.Violations.Count(v => v.Kind == "unverified-enum-member" && v.Severity == "warning"));
        }
        finally
        {
            File.Delete(executable);
        }
    }

    [Fact]
    public void Broken_bridge_pipe_leaves_members_unverified_and_is_not_retried()
    {
        var writer = new BrokenPipeWriter();
        _repo.EnumCatalogClientFactory = () =>
        {
            _starts++;
            var client = new BridgeClient(writer, new StringReader(""));
            _clients.Add(client);
            return client;
        };

        var result = ReferenceResolver.Resolve("if (NoYes::Yes && SortOrder::Ascending) return;", _repo);

        Assert.Equal(1, _starts);
        Assert.Equal(1, writer.Attempts);
        Assert.Equal(2, result.Violations.Count(v => v.Kind == "unverified-enum-member" && v.Severity == "warning"));
    }

    [Fact]
    public void An_owned_bridge_with_a_broken_process_pipe_can_be_disposed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var executable = Path.Combine(Environment.SystemDirectory, "where.exe");
        Assert.True(File.Exists(executable));
        using (var bridge = new BridgeClient(new BridgeOptions { ExecutablePath = executable }))
        {
            Assert.ThrowsAny<IOException>(() => bridge.SendAsync(
                "readEnum", new JsonObject { ["name"] = new string('X', 1_000_000) })
                .GetAwaiter().GetResult());
        }
        using var catalog = new EnumMemberCatalog(
            () => new BridgeClient(new BridgeOptions { ExecutablePath = executable }), ownsClient: true);

        Assert.Null(catalog.MemberNames(new string('X', 1_000_000)));
    }

    [Fact]
    public void Bridge_factory_access_failure_is_not_retried()
    {
        _repo.EnumCatalogClientFactory = () =>
        {
            _starts++;
            throw new UnauthorizedAccessException("Bridge access denied.");
        };

        var result = ReferenceResolver.Resolve("if (NoYes::Yes && SortOrder::Ascending) return;", _repo);

        Assert.Equal(1, _starts);
        Assert.Equal(2, result.Violations.Count(v => v.Kind == "unverified-enum-member" && v.Severity == "warning"));
    }

    [Fact]
    public void Unexpected_bridge_factory_failure_propagates()
    {
        _repo.EnumCatalogClientFactory = () => throw new InvalidOperationException("Unexpected failure.");

        Assert.Throws<InvalidOperationException>(
            () => ReferenceResolver.Resolve("if (NoYes::Yes) return;", _repo));
    }

    [Fact]
    public void Exhausted_budget_does_not_start_the_bridge()
    {
        using var catalog = new EnumMemberCatalog(() => { _starts++; return null; }, ownsClient: false, TimeSpan.Zero);

        Assert.Null(catalog.MemberNames("NoYes"));
        Assert.Null(catalog.MemberNames("SortOrder"));
        Assert.Equal(0, _starts);
    }

    private sealed class BrokenPipeWriter : TextWriter
    {
        public int Attempts { get; private set; }
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            Attempts++;
            throw new IOException("Broken bridge pipe.");
        }
    }

    private sealed class RequestWriter(ReplyReader reader) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value != '\n') { _line.Append(value); return; }
            reader.OnRequest(_line.ToString());
            _line.Clear();
        }
    }

    private sealed class ReplyReader(Func<JsonObject, JsonObject> respond) : TextReader
    {
        private readonly Queue<string> _replies = new();

        public void OnRequest(string line)
            => _replies.Enqueue(respond(JsonNode.Parse(line)!.AsObject()).ToJsonString());

        public override string? ReadLine() => _replies.Count == 0 ? null : _replies.Dequeue();
    }
}
