using MeowBox.Core.Models;

namespace MeowBox.Core.Contracts;

public static class WorkerPipeConstants
{
    public const string PipeName = "MeowBox.WorkerPipe";
}

public static class ControllerPipeConstants
{
    public const string PipeName = "MeowBox.ControllerPipe";
}

public static class TouchpadPipeConstants
{
    public const string PipeName = "MeowBox.TouchpadStream";
}

public static class WorkerCommandType
{
    public const string GetStatus = "GetStatus";
    public const string StopWorker = "StopWorker";
    public const string ReloadConfig = "ReloadConfig";
    public const string GetBatteryControlState = "GetBatteryControlState";
    public const string EnterBatterySaver = "EnterBatterySaver";
    public const string ExitBatterySaver = "ExitBatterySaver";
    public const string SetPerformanceMode = "SetPerformanceMode";
    public const string SetChargeLimit = "SetChargeLimit";
    public const string PreviewOsd = "PreviewOsd";
    public const string GetNfcStatus = "GetNfcStatus";
    public const string ReadNfcTag = "ReadNfcTag";
    public const string WriteNfcNdef = "WriteNfcNdef";
    public const string RestoreNfcImage = "RestoreNfcImage";
    public const string AnnounceState = "AnnounceState";
}

public static class WorkerNotificationType
{
    public const string Started = "Started";
    public const string Stopped = "Stopped";
}

public sealed class WorkerRequest
{
    public static WorkerRequest ForPerformanceMode(string modeKey) =>
        modeKey == BatteryControlCatalog.Battery
            ? new WorkerRequest { Command = WorkerCommandType.EnterBatterySaver }
            : new WorkerRequest { Command = WorkerCommandType.SetPerformanceMode, PerformanceModeKey = modeKey };

    public string Command { get; set; } = WorkerCommandType.GetStatus;

    public string? PerformanceModeKey { get; set; }

    public int? ChargeLimitPercent { get; set; }

    public string? OsdDisplayMode { get; set; }

    public int? OsdDurationMs { get; set; }

    public int? OsdSizePercent { get; set; }

    public string? PreviewAssetKey { get; set; }

    public string? PreviewLabel { get; set; }

    public string? NfcRecordKind { get; set; }

    public string? NfcPayloadText { get; set; }

    public string? NfcLanguage { get; set; }

    public string? NfcImageBase64 { get; set; }

    public bool NfcRestoreFactory { get; set; }
}

public sealed class WorkerResponse
{
    public bool Success { get; set; }

    public string? Error { get; set; }

    public WorkerStatus? Status { get; set; }

    public BatteryControlState? Battery { get; set; }

    public NfcStatusSnapshot? NfcStatus { get; set; }

    public NfcReadResult? NfcRead { get; set; }

    public NfcWriteResult? NfcWrite { get; set; }
}

public sealed class WorkerStatus
{
    public bool IsRunning { get; set; }

    public bool IsElevated { get; set; }

    public bool IsListening { get; set; }

    public bool IsTrayIconVisible { get; set; }

    public string LastEventSummary { get; set; } = string.Empty;

    public string ConfigPath { get; set; } = string.Empty;

    public string StateMessage { get; set; } = string.Empty;

    public BatteryControlState? Battery { get; set; }

    public TouchpadLiveStateSnapshot Touchpad { get; set; } = new();
}

public sealed class WorkerNotification
{
    public string Type { get; set; } = WorkerNotificationType.Started;

    public WorkerStatus? Status { get; set; }
}

public sealed class WorkerNotificationAck
{
    public bool Success { get; set; }
}
