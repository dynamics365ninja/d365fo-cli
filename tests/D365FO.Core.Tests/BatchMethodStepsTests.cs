using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using D365FO.Core;
using D365FO.Core.Bridge;
using D365FO.Core.Index;
using D365FO.Core.Journal;
using Xunit;

namespace D365FO.Core.Tests;

/// <summary>Method steps in <c>modify batch</c>: many methods in one write, checked against each other.</summary>
[Collection(EnvironmentCollectionDefinition.Name)]
public sealed class BatchMethodStepsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"batchmethods-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _journalDb;
    private readonly MetadataRepository _repo;
    private readonly string? _prevCustomModels;
    private readonly Dictionary<string, string> _objects = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FmTripTest"] = ClassXml("FmTripTest", "    public void setUp()\n    {\n    }\n"),
        ["FmTripHelper"] = ClassXml("FmTripHelper", null),
        ["FmStandard"] = ClassXml("FmStandard", null),
    };
    private readonly List<(string Name, string Xml)> _writes = new();

    public BatchMethodStepsTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "test.sqlite");
        _journalDb = Path.Combine(_root, "index.sqlite");
        _prevCustomModels = Environment.GetEnvironmentVariable("D365FO_CUSTOM_MODELS");
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", "FleetCustom");
        _repo = new MetadataRepository(_dbPath);
        _repo.EnsureSchema();
        _repo.ApplyExtract(ExtractBatch.Empty("FleetCustom") with
        {
            IsCustom = true,
            Classes = new[]
            {
                new ExtractedClass("FmTripTest", null, false, false, "x", new[] { new ExtractedMethod("setUp", "public void setUp()", "void", false) }),
                new ExtractedClass("FmTripHelper", null, false, false, "x", Array.Empty<ExtractedMethod>()),
            },
        });
        _repo.ApplyExtract(ExtractBatch.Empty("FleetStandard") with
        {
            Classes = new[] { new ExtractedClass("FmStandard", null, false, false, "x", Array.Empty<ExtractedMethod>()) },
        });
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("D365FO_CUSTOM_MODELS", _prevCustomModels);
        SqlitePool.ReleaseFor(_dbPath);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static string ClassXml(string name, string? setUp) =>
        $"<AxClass><Name>{name}</Name><SourceCode><Declaration><![CDATA[\npublic class {name}\n{{\n}}\n]]></Declaration><Methods>"
        + (setUp is null ? "" : $"<Method><Name>setUp</Name><Source><![CDATA[\n{setUp}\n]]></Source></Method>")
        + "</Methods></SourceCode></AxClass>";

    private static string Step(string op, string? member, string? source = null, string? body = null, string? obj = null)
    {
        var step = new JsonObject { ["operation"] = op };
        if (member is not null) step["member"] = member;
        if (source is not null) step["source"] = source;
        if (body is not null) step["body"] = body;
        if (obj is not null) { step["kind"] = "class"; step["object"] = obj; }
        return step.ToJsonString();
    }

    private ToolResult<object> Run(string[] steps, string? obj = "FmTripTest", bool dryRun = false)
    {
        var json = "[" + string.Join(",", steps) + "]";
        var parsed = BatchStepParser.Parse(json, "class", obj ?? "", null);
        using var harness = FakeBridge.Create(request =>
        {
            var args = (JsonObject)request["params"]!;
            var name = (string?)args["name"] ?? "";
            JsonObject result;
            switch ((string?)request["method"])
            {
                case "readObjectXml":
                    result = new JsonObject { ["ok"] = true, ["xml"] = _objects[name] };
                    break;
                case "updateObject":
                    _writes.Add((name, (string)args["xml"]!));
                    result = new JsonObject { ["ok"] = true };
                    break;
                default:
                    result = new JsonObject { ["deserialized"] = true, ["dropped"] = new JsonArray() };
                    break;
            }
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone(), ["result"] = result };
        });
        var header = new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.SetProperty, Kind = "class", ObjectName = obj ?? "", Member = "batch",
            DryRun = dryRun, Batch = obj is null ? null : parsed,
        };
        return obj is null
            ? ObjectModifyEngine.ModifyManyCore(parsed, header, _repo, harness.Client, _journalDb)
            : ObjectModifyEngine.ModifyCore(header, _repo, harness.Client, _journalDb);
    }

    private static string Method(string name, string body = "", string signature = "public void") =>
        $"{signature} {name}()\n{{\n{body}\n}}";

    [Fact]
    public void Many_methods_are_one_write_and_may_call_each_other_in_any_order()
    {
        var result = Run([
            Step("add-method", "first", Method("first", "    FmTripTest::second();")),
            Step("add-method", "second", Method("second", signature: "public static void")),
            Step("method", "setUp", body: "FmTripTest::second();"),
        ]);

        Assert.True(result.Ok, result.Error?.Message);
        var (_, xml) = Assert.Single(_writes);
        Assert.Contains("<Name>first</Name>", xml);
        Assert.Contains("<Name>second</Name>", xml);
        Assert.Contains("public void setUp()", xml);   // the body step kept the signature
        Assert.Single(ModificationJournal.ForIndex(_journalDb).List());
    }

    [Fact]
    public void A_refused_method_discards_the_batch_and_names_the_step()
    {
        var result = Run([
            Step("add-method", "first", Method("first")),
            Step("add-method", "second", Method("second", "    FmTripTest::nowhere();")),
        ]);

        Assert.False(result.Ok);
        Assert.Equal(D365FoErrorCodes.ValidationFailed, result.Error!.Code);
        Assert.Contains("FmTripTest::nowhere", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains("Step 2 of 2", result.Error.Hint!, StringComparison.Ordinal);
        Assert.Empty(_writes);
    }

    [Fact]
    public void The_new_signature_is_what_a_caller_must_match()
    {
        string Call(string args) => Step("add-method", "caller", Method("caller", $"    FmTripHelper::build({args});"), obj: "FmTripTest");
        var build = Step("add-method", "build", "public static void build(int _a, int _b = 2)\n{\n}", obj: "FmTripHelper");

        Assert.True(Run([Call("1"), build], obj: null).Ok);
        Assert.Equal(2, _writes.Count);

        var wrong = Run([Call("1, 2, 3"), build], obj: null);
        Assert.Contains("arity-mismatch", JsonSerializer.Serialize(wrong.Data), StringComparison.Ordinal);
    }

    [Fact]
    public void An_object_that_calls_a_refused_object_is_refused_too_and_not_written()
    {
        // The caller comes first, so it must not be written before the helper turns out to be bad.
        var result = Run([
            Step("add-method", "caller", Method("caller", "    FmTripHelper::build();"), obj: "FmTripTest"),
            Step("add-method", "build", Method("build", "    FmTripHelper::nowhere();", "public static void"), obj: "FmTripHelper"),
        ], obj: null);

        Assert.False(result.Ok);
        Assert.Empty(_writes);
        Assert.Contains("this batch refused that object", JsonSerializer.Serialize(result.Data), StringComparison.Ordinal);
    }

    [Fact]
    public void A_dry_run_checks_the_methods_and_writes_nothing()
    {
        var result = Run([Step("add-method", "first", Method("first"))], dryRun: true);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Empty(_writes);
    }

    [Fact]
    public void Remove_and_add_of_the_same_name_replaces_the_method()
    {
        var result = Run([Step("remove-method", "setUp"), Step("add-method", "setUp", Method("setUp", signature: "public final void"))]);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Contains("public final void setUp()", _writes[0].Xml);
        Assert.Contains(result.Warnings!, w => w.StartsWith("FmTripTest.setUp: Callers", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("add-method", "other", "public void first()\n{\n}", null)]
    [InlineData("add-method", "setUp", "public void setUp()\n{\n}", null)]
    [InlineData("add-method", "first", null, "return;")]
    [InlineData("add-method", "first", null, null)]
    [InlineData("method", "setUp", null, null)]
    [InlineData("method", "nowhere", null, "return;")]
    [InlineData("remove-method", "nowhere", null, null)]
    public void A_step_the_single_command_refuses_is_refused(string op, string member, string? source, string? body)
    {
        Assert.False(Run([Step(op, member, source, body)]).Ok);
        Assert.Empty(_writes);
    }

    [Fact]
    public void A_class_of_another_model_is_refused()
    {
        var result = Run([Step("add-method", "first", Method("first"))], obj: "FmStandard");

        Assert.False(result.Ok);
        Assert.Contains("not a configured custom model", result.Error!.Message, StringComparison.Ordinal);
        Assert.Empty(_writes);
    }

    [Fact]
    public void The_parser_reads_files_takes_the_name_from_the_source_and_refuses_misplaced_keys()
    {
        var step = Assert.Single(BatchStepParser.Parse(
            """[{ "operation": "add-method", "sourceFile": "first.xpp" }]""", "class", "FmTripTest", null, path => path == "first.xpp" ? Method("first") : ""));
        Assert.Equal("first", step.Member);
        Assert.Equal(Method("first"), step.Source);

        string Refused(string json, Func<string, string>? read = null) =>
            Assert.Throws<InvalidOperationException>(() => BatchStepParser.Parse(json, "class", "FmTripTest", null, read)).Message;
        Assert.Contains("d365fo command only", Refused("""[{ "operation": "add-method", "sourceFile": "a.xpp" }]"""));
        Assert.Contains("not both", Refused("""[{ "operation": "add-method", "source": "x", "sourceFile": "a.xpp" }]""", _ => ""));
        Assert.Contains("cannot read", Refused("""[{ "operation": "add-method", "sourceFile": "a.xpp" }]""", _ => throw new FileNotFoundException("gone")));
        Assert.Contains("belongs to add-method", Refused("""[{ "operation": "add-index", "member": "Idx", "source": "x" }]"""));
    }

    /// <summary>Routes each request line to a responder; kept per test file, as the others do.</summary>
    private sealed class FakeBridge : IDisposable
    {
        public BridgeClient Client { get; }

        private FakeBridge(BridgeClient client) => Client = client;

        public static FakeBridge Create(Func<JsonObject, JsonObject> respondWith)
        {
            var reader = new DeferredResponseReader(respondWith);
            return new FakeBridge(new BridgeClient(writer: new TeeWriter(reader), reader: reader));
        }

        public void Dispose() => Client.Dispose();
    }

    private sealed class TeeWriter : TextWriter
    {
        private readonly DeferredResponseReader _signal;
        private readonly StringBuilder _buffer = new();

        public TeeWriter(DeferredResponseReader signal) => _signal = signal;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                var line = _buffer.ToString();
                _buffer.Clear();
                _signal.OnRequest(line);
            }
            else
            {
                _buffer.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            foreach (var ch in value) Write(ch);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }
    }

    private sealed class DeferredResponseReader : TextReader
    {
        private readonly Func<JsonObject, JsonObject> _respondWith;
        private readonly Queue<string> _queued = new();

        public DeferredResponseReader(Func<JsonObject, JsonObject> respondWith) => _respondWith = respondWith;

        public void OnRequest(string requestLine)
        {
            var parsed = JsonNode.Parse(requestLine) as JsonObject
                ?? throw new InvalidOperationException("bad request JSON");
            _queued.Enqueue(_respondWith(parsed).ToJsonString());
        }

        public override string? ReadLine() => _queued.Count == 0 ? null : _queued.Dequeue();
    }
}
