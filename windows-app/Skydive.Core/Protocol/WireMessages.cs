using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skydive.Core.Protocol;

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false
    };
}

public sealed record Envelope(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("data")] JsonElement Data,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("session")] string? Session = null,
    [property: JsonPropertyName("ts")] double? Ts = null
);

public sealed record OutgoingEnvelope<T>(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("data")] T Data,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("session")] string? Session = null,
    [property: JsonPropertyName("ts")] double? Ts = null
);

public sealed record DisplayInfo(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("width_pt")] double WidthPt,
    [property: JsonPropertyName("height_pt")] double HeightPt,
    [property: JsonPropertyName("scale")] double Scale,
    [property: JsonPropertyName("origin")] double[] Origin
);

public sealed record SessionCreateData(
    [property: JsonPropertyName("client")] string Client,
    [property: JsonPropertyName("displays")] List<DisplayInfo> Displays,
    [property: JsonPropertyName("modes")] List<string> Modes,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("input_backend")] string InputBackend,
    [property: JsonPropertyName("target_app")] string? TargetApp,
    [property: JsonPropertyName("capabilities")] List<string> Capabilities,
    [property: JsonPropertyName("drive_consent")] bool? DriveConsent,
    [property: JsonPropertyName("capture")] string Capture,
    [property: JsonPropertyName("confirmations")] bool? Confirmations,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("app_notes")] bool? AppNotes,
    [property: JsonPropertyName("owner_nonce")] string? OwnerNonce,
    [property: JsonPropertyName("owner_proof")] string? OwnerProof
);

public sealed record SessionCreatedData(
    [property: JsonPropertyName("session")] string Session,
    [property: JsonPropertyName("brain")] string Brain,
    [property: JsonPropertyName("provider")] string? Provider = null,
    [property: JsonPropertyName("decider")] string? Decider = null,
    [property: JsonPropertyName("routines")] bool? Routines = null,
    [property: JsonPropertyName("voice_local")] bool? VoiceLocal = null,
    [property: JsonPropertyName("owner_proof")] string? OwnerProof = null
);

public sealed record InputTextAppendData(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("routine_only")] bool? RoutineOnly = null,
    [property: JsonPropertyName("replay")] bool? Replay = null
);

public sealed record EmptyData;

public sealed record PointCoord(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y
);

public sealed record TargetPoint(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("display")] uint? Display = null
);

public sealed record ElementRef(
    [property: JsonPropertyName("table")] string Table,
    [property: JsonPropertyName("n")] int N
);

public sealed record CommandImage(
    [property: JsonPropertyName("png")] string Png,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height
);

public sealed record WireCommand(
    [property: JsonPropertyName("cmd_id")] string CmdId,
    [property: JsonPropertyName("line")] string Line,
    [property: JsonPropertyName("seq")] uint? Seq = null,
    [property: JsonPropertyName("frame_seq")] uint? FrameSeq = null,
    [property: JsonPropertyName("mode")] string? Mode = null,
    [property: JsonPropertyName("target")] TargetPoint? Target = null,
    [property: JsonPropertyName("element")] ElementRef? Element = null,
    [property: JsonPropertyName("ax_only")] bool? AxOnly = null,
    [property: JsonPropertyName("image")] CommandImage? Image = null
);

public sealed record CommandsData(
    [property: JsonPropertyName("cmds")] List<WireCommand> Cmds,
    [property: JsonPropertyName("turn")] string? Turn = null,
    [property: JsonPropertyName("frame_seq")] uint? FrameSeq = null
);

public sealed record CommandResult(
    [property: JsonPropertyName("cmd_id")] string CmdId,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("at")] double At,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("observed")] Dictionary<string, object?>? Observed = null
);

public sealed record CommandResultsData(
    [property: JsonPropertyName("results")] List<CommandResult> Results
);

public sealed record InputNackData(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("cmd_ids")] List<string> CmdIds,
    [property: JsonPropertyName("released")] List<string> Released
);

public sealed record ConfirmRequestData(
    [property: JsonPropertyName("confirm_id")] string ConfirmId,
    [property: JsonPropertyName("cmd_id")] string? CmdId,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("countdown_s")] double CountdownS
);

public sealed record ConfirmReplyData(
    [property: JsonPropertyName("confirm_id")] string ConfirmId,
    [property: JsonPropertyName("approved")] bool Approved
);

public sealed record AxFocusInfo(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("context")] string? Context = null,
    [property: JsonPropertyName("after_cmd")] string? AfterCmd = null
);

public sealed record ClientStateData(
    [property: JsonPropertyName("held")] List<string> Held,
    [property: JsonPropertyName("pointer")] PointCoord Pointer,
    [property: JsonPropertyName("frontmost_app")] string? FrontmostApp = null,
    [property: JsonPropertyName("drive_consent")] bool? DriveConsent = null,
    [property: JsonPropertyName("ax_focus")] AxFocusInfo? AxFocus = null,
    [property: JsonPropertyName("frames_held")] string? FramesHeld = null,
    [property: JsonPropertyName("frames_held_since")] double? FramesHeldSince = null
);

public sealed record FrameMetaData(
    [property: JsonPropertyName("seq")] uint Seq,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("display")] uint Display,
    [property: JsonPropertyName("scale")] double Scale,
    [property: JsonPropertyName("changed_rect")] int[]? ChangedRect = null,
    [property: JsonPropertyName("region")] double[]? Region = null,
    [property: JsonPropertyName("windows")] int? Windows = null,
    [property: JsonPropertyName("captured")] double? Captured = null
);

public sealed record AxElementInfo(
    [property: JsonPropertyName("n")] int N,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("w")] int W,
    [property: JsonPropertyName("h")] int H,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("placeholder")] string? Placeholder = null,
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("value")] string? Value = null,
    [property: JsonPropertyName("enabled")] bool? Enabled = null,
    [property: JsonPropertyName("help")] string? Help = null,
    [property: JsonPropertyName("ancestor")] string? Ancestor = null,
    [property: JsonPropertyName("dialog")] string? Dialog = null,
    [property: JsonPropertyName("layer")] string? Layer = null
);

public sealed record AxElementsData(
    [property: JsonPropertyName("table")] string Table,
    [property: JsonPropertyName("frame_seq")] uint FrameSeq,
    [property: JsonPropertyName("frame")] int[] Frame,
    [property: JsonPropertyName("elements")] List<AxElementInfo>? Elements = null,
    [property: JsonPropertyName("truncated")] bool? Truncated = null,
    [property: JsonPropertyName("unchanged")] bool? Unchanged = null
);

public sealed record AxQueryData(
    [property: JsonPropertyName("query_id")] string QueryId,
    [property: JsonPropertyName("app")] string? App = null
);

public sealed record AxResultData(
    [property: JsonPropertyName("query_id")] string QueryId,
    [property: JsonPropertyName("app")] string? App,
    [property: JsonPropertyName("elements")] List<AxElementInfo> Elements,
    [property: JsonPropertyName("windows")] List<int[]>? Windows = null,
    [property: JsonPropertyName("frame")] int[]? Frame = null
);

public sealed record DrawEventData(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("ids")] List<string>? Ids = null,
    [property: JsonPropertyName("by")] string? By = null
);

public sealed record LabelUpdatedData(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("detail")] string? Detail = null
);

public sealed record SafetyEventData(
    [property: JsonPropertyName("cmd_id")] string CmdId,
    [property: JsonPropertyName("risk")] double? Risk = null,
    [property: JsonPropertyName("outcome")] string? Outcome = null,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("target")] TargetPoint? Target = null,
    [property: JsonPropertyName("frame_seq")] uint? FrameSeq = null,
    [property: JsonPropertyName("withdrawn")] bool? Withdrawn = null
);

public sealed record SayData(
    [property: JsonPropertyName("text")] string Text
);

public sealed record ErrorData(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message
);

public sealed record TaskUpdatedData(
    [property: JsonPropertyName("task_id")] JsonElement TaskId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("origin")] string? Origin = null
);

public sealed record LiveStartData(
    [property: JsonPropertyName("provider")] string? Provider = null,
    [property: JsonPropertyName("speak")] bool? Speak = null,
    [property: JsonPropertyName("allow_cloud")] bool? AllowCloud = null
);

public sealed record LiveStateData(
    [property: JsonPropertyName("on")] bool On,
    [property: JsonPropertyName("provider")] string? Provider = null,
    [property: JsonPropertyName("fps")] double? Fps = null,
    [property: JsonPropertyName("audio_rate")] int? AudioRate = null,
    [property: JsonPropertyName("error")] string? Error = null
);

public sealed record LiveTranscriptData(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("final")] bool? Final = null
);

public sealed record InkDrawData(
    [property: JsonPropertyName("shape")] string Shape,
    [property: JsonPropertyName("params")] Dictionary<string, JsonElement> Params,
    [property: JsonPropertyName("color")] string? Color = null,
    [property: JsonPropertyName("ttl_ms")] int? TtlMs = null
);
