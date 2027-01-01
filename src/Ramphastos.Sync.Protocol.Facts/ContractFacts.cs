using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Ramphastos.Patch;
using Ramphastos.Sync.Protocol;
using Xunit;

namespace Ramphastos.Sync.Protocol.Facts;

public class ContractFacts
{
    private static SyncMessage RoundTrip(SyncMessage m)
    {
        var wire = SyncMessageSerializer.Serialize(m);
        var back = SyncMessageSerializer.Deserialize(wire);
        // Structural equality: re-serialized envelope must be identical.
        SyncMessageSerializer.Serialize(back).ToJsonString()
            .Should().Be(wire.ToJsonString());
        return back;
    }

    [Fact]
    public void Pull_round_trips() =>
        RoundTrip(new SyncPullMessage
        {
            Device = "dev_1", Profile = 3, Cursor = 18422,
            Limits = new SyncLimits(500, 4194304),
        }).Should().BeOfType<SyncPullMessage>();

    [Fact]
    public void Pull_resync_scopes_round_trip()
    {
        var back = (SyncPullMessage)RoundTrip(new SyncPullMessage
        {
            Device = "dev_1", Profile = 3, Cursor = 18422,
            Resync = ["dept/a", "dept/b"],
        });
        back.Resync.Should().BeEquivalentTo("dept/a", "dept/b");
    }

    [Fact]
    public void Page_round_trips()
    {
        var page = new SyncPageMessage
        {
            Profile = 4, From = 18422, To = 18871, Last = false,
            Capability = [new CapabilityOp { Op = CapabilityOpKind.Revoke, Scope = "obj/4412" }],
            Ops =
            [
                new PageOp
                {
                    Agg = "wo/9f3e", Seq = 55,
                    Diff = [new PatchOp { Op = PatchOp.Replace, Path = "/title", Value = JsonValue.Create("x") }],
                },
            ],
        };
        var back = (SyncPageMessage)RoundTrip(page);
        back.Ops.Should().HaveCount(1);
        back.Capability.Should().HaveCount(1);
    }

    [Fact]
    public void Page_op_scope_and_resolution_round_trip()
    {
        var page = new SyncPageMessage
        {
            Profile = 2, From = 5, To = 7, Last = true,
            Ops =
            [
                new PageOp
                {
                    Agg = "wo/9f3e", Seq = 55, Scope = "dept/a",
                    Diff = [new PatchOp { Op = PatchOp.Replace, Path = "/title", Value = JsonValue.Create("x") }],
                },
                new PageOp
                {
                    Agg = "wo/9f3e", Seq = 56, Scope = "dept/a", Diff = [],
                    Resolution = new SyncResolution
                    {
                        Op = "c-92", Conflict = "9f3e", Mode = "theirs",
                        Reason = "server wins", By = "u2",
                    },
                },
            ],
        };
        var back = (SyncPageMessage)RoundTrip(page);
        back.Ops[0].Scope.Should().Be("dept/a");
        var res = back.Ops[1].Resolution!;
        res.Op.Should().Be("c-92");
        res.Mode.Should().Be("theirs");
        res.Reason.Should().Be("server wins");
        res.By.Should().Be("u2");
    }

    [Fact]
    public void Conflict_record_lifecycle_fields_round_trip()
    {
        var result = (SyncResultMessage)RoundTrip(new SyncResultMessage
        {
            Conflicts =
            [
                new SyncConflict
                {
                    Op = "c-92", Agg = "po/7a1", Base = 12, Current = 15,
                    Id = "deadbeef", State = "resolved", Mode = "ours",
                    Reason = "client was right",
                },
                new SyncConflict
                {
                    Op = "c-93", Agg = "po/7a1", Base = 12, Current = 15,
                    Id = "beefdead", State = "open",
                    Cause = "profile has no write right for scope 'obj/4412'",
                },
            ],
        });
        var c = result.Conflicts[0];
        c.Id.Should().Be("deadbeef");
        c.State.Should().Be("resolved");
        c.Mode.Should().Be("ours");
        c.Reason.Should().Be("client was right");
        var open = result.Conflicts[1];
        open.Cause.Should().Be("profile has no write right for scope 'obj/4412'");
        open.Reason.Should().BeNull("open records carry Cause, not Reason");
    }

    [Fact]
    public void Push_round_trips() =>
        RoundTrip(new SyncPushMessage
        {
            Device = "dev_2",
            Ops =
            [
                new PushOp
                {
                    Id = "c-91", Agg = "wo/9f3e", Base = 55, Group = "t-1",
                    Diff = [new PatchOp { Op = PatchOp.Add, Path = "/lines/i9", Value = JsonValue.Create(3) }],
                },
            ],
        }).Should().BeOfType<SyncPushMessage>();

    [Fact]
    public void Result_round_trips() =>
        RoundTrip(new SyncResultMessage
        {
            Acks = ["c-91"],
            Conflicts =
            [
                new SyncConflict
                {
                    Op = "c-92", Agg = "po/7a1", Base = 12, Current = 15,
                    TheirDiff = [new PatchOp { Op = PatchOp.Replace, Path = "/qty", Value = JsonValue.Create(4) }],
                    OurDiff = [new PatchOp { Op = PatchOp.Replace, Path = "/qty", Value = JsonValue.Create(2) }],
                },
            ],
        }).Should().BeOfType<SyncResultMessage>();

    [Fact]
    public void Capability_ops_serialize_before_data_ops_in_a_page()
    {
        var wire = SyncMessageSerializer.Serialize(new SyncPageMessage
        {
            Profile = 1, From = 0, To = 1, Last = true,
            Capability = [new CapabilityOp { Op = CapabilityOpKind.Grant, Scope = "obj/1" }],
            Ops = [new PageOp { Agg = "a/1", Seq = 1, Diff = [] }],
        });
        var keys = wire.Select(kv => kv.Key).ToList();
        keys.IndexOf("capability").Should().BeLessThan(keys.IndexOf("ops"),
            "capability ops always precede data ops in a page");
    }

    [Fact]
    public void Unknown_major_version_is_rejected()
    {
        var wire = JsonNode.Parse("""{"v":2,"type":"sync-pull","device":"d","profile":1,"cursor":0}""")!.AsObject();
        var act = () => SyncMessageSerializer.Deserialize(wire);
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Unknown_type_is_rejected()
    {
        var wire = JsonNode.Parse("""{"v":1,"type":"sync-teleport"}""")!.AsObject();
        var act = () => SyncMessageSerializer.Deserialize(wire);
        act.Should().Throw<JsonException>();
    }
}
