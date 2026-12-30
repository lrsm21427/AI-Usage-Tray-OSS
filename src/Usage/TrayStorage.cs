using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace CodexTray;

internal static class TrayStorage
{
    // Offline tests must never read or update the signed-in user's settings.
    public static string DirectoryPath { get; } = Resolve();

    private static string Resolve()
    {
        if (Environment.GetEnvironmentVariable("AI_TRAY_OFFLINE") == "1")
        {
            var folder = Environment.GetEnvironmentVariable("AI_TRAY_DATA_DIR");
            if (!string.IsNullOrEmpty(folder) && Path.IsPathFullyQualified(folder)) return folder;
            return Path.Combine(Path.GetTempPath(), "AIUsageTray-Offline", Environment.ProcessId.ToString());
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUsageTray");
    }
}

// Use the same schema for existing WPF files and the NativeAOT reader.
[JsonSerializable(typeof(List<QuotaSample>), TypeInfoPropertyName = "QuotaSamples")]
[JsonSerializable(typeof(List<Limit>), TypeInfoPropertyName = "Limits")]
[JsonSerializable(typeof(IReadOnlyList<UsageEntry>), TypeInfoPropertyName = "Entries")]
internal sealed partial class TrayJson : JsonSerializerContext { }
