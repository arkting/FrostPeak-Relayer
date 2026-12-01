using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;
using System.Reflection;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace FrostPeak.Relayer.Configuration
{
    internal sealed class ConfigurationRepairDeclinedException : Exception { }

    internal sealed class StringBooleanConverter : JsonConverter<bool>
    {
        public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && bool.TryParse(reader.GetString(), out var value)) return value;
            throw new JsonException("Expected a boolean string.");
        }

        public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value ? "true" : "false");
    }

    internal sealed class StringIntegerConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String
                && int.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return value;
            throw new JsonException("Expected an integer string.");
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
    }

    internal sealed class EmptyStringNullableIntConverter : JsonConverter<int?>
    {
        public override bool HandleNull => true;

        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var text = reader.GetString();
                if (text == string.Empty) return null;
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return value;
            }
            throw new JsonException("Expected an integer or an empty string.");
        }

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value.HasValue) writer.WriteStringValue(value.Value.ToString(CultureInfo.InvariantCulture));
            else writer.WriteStringValue(string.Empty);
        }
    }

    internal sealed class CompactNullableIntArrayConverter : JsonConverter<int?[]>
    {
        public override int?[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected an array.");
            var values = new List<int?>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var value))
                    throw new JsonException("Expected an integer array item.");
                values.Add(value);
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Unterminated array.");
            return values.ToArray();
        }

        public override void Write(Utf8JsonWriter writer, int?[] values, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var value in values ?? Array.Empty<int?>())
                if (value.HasValue) writer.WriteNumberValue(value.Value);
            writer.WriteEndArray();
        }
    }

    internal sealed record IpAddressRange(byte[] Start, byte[] End)
    {
        public bool Contains(IPAddress address)
        {
            var bytes = IpRestrictionRules.Normalize(address).GetAddressBytes();
            return bytes.Length == Start.Length && bytes.AsSpan().SequenceCompareTo(Start) >= 0
                && bytes.AsSpan().SequenceCompareTo(End) <= 0;
        }
    }

    internal static class IpRestrictionRules
    {
        public static string[] Modes { get; } = ["disabled", "whitelist", "blacklist"];

        public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        public static bool TryParseEntry(string value, out IpAddressRange range)
        {
            range = null!;
            var parts = value.Split('~', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2 || !IPAddress.TryParse(parts[0], out var startAddress)) return false;
            startAddress = Normalize(startAddress);
            var start = startAddress.GetAddressBytes();
            var end = start;
            if (parts.Length == 2)
            {
                IPAddress endAddress;
                if (startAddress.AddressFamily == AddressFamily.InterNetwork
                    && byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var lastOctet))
                {
                    var octets = startAddress.GetAddressBytes();
                    if (lastOctet < octets[3]) return false;
                    octets[3] = lastOctet;
                    endAddress = new IPAddress(octets);
                }
                else if (IPAddress.TryParse(parts[1], out var parsedEnd)) endAddress = parsedEnd;
                else return false;

                endAddress = Normalize(endAddress);
                if (endAddress.AddressFamily != startAddress.AddressFamily) return false;
                end = endAddress.GetAddressBytes();
                if (start.AsSpan().SequenceCompareTo(end) > 0) return false;
            }
            range = new IpAddressRange(start, end);
            return true;
        }

        public static bool TryNormalizeEntries(string value, out string normalized)
        {
            var lines = new List<string>();
            var valid = true;
            foreach (var rawLine in value.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (!TryParseEntry(line, out _))
                {
                    valid = false;
                    continue;
                }
                lines.Add(line);
            }
            normalized = string.Join(Environment.NewLine, lines);
            return valid;
        }

        public static IpAddressRange[] ParseEntries(string value) => value
            .Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => TryParseEntry(line.Trim(), out var range) ? range : null)
            .Where(range => range is not null).Cast<IpAddressRange>().ToArray();
    }

    internal sealed class AppSettings
    {
        public const int MaxConcurrentUploadsLimit = 10;
        public const int MaxConcurrentUploadsDefault = 2;
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        };
        private static readonly string[][] MutuallyExclusiveBooleanGroups = Array.Empty<string[]>();

        [JsonPropertyOrder(1)]
        public string WebDisplayName
        {
            get => _webDisplayName;
            set => _webDisplayName = value ?? string.Empty;
        }

        [JsonPropertyOrder(2)]
        public string ClientIconData { get; set; } = string.Empty;

        [JsonPropertyOrder(3)]
        public string ClientIconMimeType { get; set; } = string.Empty;

        [JsonPropertyOrder(4)]
        public string CustomDownloadAddress { get; set; } = string.Empty;

        [JsonIgnore]
        public string EffectiveCustomDownloadAddress =>
            string.IsNullOrWhiteSpace(CustomDownloadAddress) ? string.Empty : CustomDownloadAddress.Trim();

        public const int DefaultPort = 48000;
        private string _listenIp = string.Empty;
        [JsonPropertyOrder(5)]
        public string ListenIp
        {
            get => _listenIp;
            set => _listenIp = value?.Trim() ?? string.Empty;
        }
        [JsonIgnore]
        public string EffectiveListenIp => string.IsNullOrWhiteSpace(ListenIp) ? "0.0.0.0" : ListenIp;
        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(6)]
        public int? Port { get; set; }
        [JsonIgnore]
        public int EffectivePort => Port ?? DefaultPort;

        private string _storagePath = "/";
        [JsonPropertyOrder(7)]
        public string StoragePath
        {
            get => _storagePath;
            set => _storagePath = string.IsNullOrWhiteSpace(value) ? "/" : value.Trim();
        }

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(8)]
        public bool UseDeduplication { get; set; } = true;

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(9)]
        public int? MaxFileSizeMb { get; set; }
        [JsonIgnore]
        public int EffectiveMaxFileSizeMb => MaxFileSizeMb ?? 100;

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(10)]
        public int? MaxLifetimeHours { get; set; }
        [JsonIgnore]
        public int EffectiveMaxLifetimeHours => MaxLifetimeHours ?? 168;

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(11)]
        public bool AllowVisitorCustomLifetime { get; set; }

        [JsonConverter(typeof(CompactNullableIntArrayConverter))]
        [JsonPropertyOrder(12)]
        public int?[] PresetLifetimeHours { get; set; } = Array.Empty<int?>();

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(13)]
        public bool AllowVisitorCustomDownloadCount { get; set; } = true;

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(14)]
        public int? MaxUploadSpeedMbps { get; set; }

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(15)]
        public bool EnableChunkedUpload { get; set; } = true;

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(16)]
        public int? MaxConcurrentUploads { get; set; }
        [JsonIgnore]
        public int EffectiveMaxConcurrentUploads => MaxConcurrentUploads is null
            ? MaxConcurrentUploadsDefault : Math.Clamp(MaxConcurrentUploads.Value, 1, MaxConcurrentUploadsLimit);

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(17)]
        public int? MaxDownloadSpeedMbps { get; set; }

        [JsonConverter(typeof(EmptyStringNullableIntConverter))]
        [JsonPropertyOrder(18)]
        public int? MaxConcurrentDownloads { get; set; }

        [JsonPropertyOrder(19)]
        public string IpRestrictionMode { get; set; } = "disabled";

        [JsonPropertyOrder(20)]
        public string IpRestrictionEntries { get; set; } = string.Empty;

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(21)]
        public bool EnableCustomCss { get; set; }

        [JsonPropertyOrder(22)]
        public string CustomCss { get; set; } = "<style></style>";

        [JsonConverter(typeof(StringBooleanConverter))]
        [JsonPropertyOrder(23)]
        public bool EnableCustomScript { get; set; }

        [JsonPropertyOrder(24)]
        public string CustomScript { get; set; } = "<script></script>";

        private string _webDisplayName = string.Empty;

        public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config.json");

        public static (AppSettings Settings, string Fingerprint) LoadOrCreate(Func<bool> confirmRepair)
        {
            byte[]? originalBytes = null;
            AppSettings settings;
            var needsRepair = false;
            try
            {
                if (File.Exists(FilePath))
                {
                    originalBytes = File.ReadAllBytes(FilePath);
                    var defaults = new AppSettings();
                    var normalized = JsonSerializer.SerializeToNode(defaults, JsonOptions) as JsonObject
                        ?? new JsonObject();
                    if (JsonNode.Parse(originalBytes) is JsonObject supplied)
                    {
                        foreach (var requiredName in normalized.Select(entry => entry.Key))
                            if (!supplied.ContainsKey(requiredName)) needsRepair = true;

                        foreach (var (name, value) in supplied)
                        {
                            if (!normalized.ContainsKey(name))
                            {
                                needsRepair = true;
                                continue;
                            }

                            if (name == nameof(MaxFileSizeMb) && !IsOptionalInteger(value, 1, 1048576))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(MaxLifetimeHours) && !IsOptionalInteger(value, 1, 87600))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(MaxConcurrentUploads)
                                && !IsOptionalInteger(value, 1, MaxConcurrentUploadsLimit))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name is nameof(MaxUploadSpeedMbps) or nameof(MaxDownloadSpeedMbps) or nameof(MaxConcurrentDownloads)
                                && !IsOptionalInteger(value, 0, int.MaxValue))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(Port) && !IsOptionalInteger(value, 1, 65535))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name is nameof(UseDeduplication) or nameof(AllowVisitorCustomLifetime)
                                or nameof(AllowVisitorCustomDownloadCount) or nameof(EnableChunkedUpload)
                                or nameof(EnableCustomCss) or nameof(EnableCustomScript)
                                && (value is not JsonValue boolNode || !TryGetBooleanString(boolNode, out _)))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name is nameof(ListenIp) or nameof(StoragePath) or nameof(WebDisplayName)
                                or nameof(CustomDownloadAddress)
                                or nameof(IpRestrictionMode) or nameof(IpRestrictionEntries)
                                or nameof(CustomCss) or nameof(CustomScript)
                                or nameof(ClientIconData) or nameof(ClientIconMimeType)
                                && (value is not JsonValue stringNode || !stringNode.TryGetValue<string>(out _)))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(IpRestrictionMode) && value is JsonValue modeNode
                                && modeNode.TryGetValue<string>(out var configuredMode)
                                && !IpRestrictionRules.Modes.Contains(configuredMode, StringComparer.OrdinalIgnoreCase))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(IpRestrictionEntries) && value is JsonValue entriesNode
                                && entriesNode.TryGetValue<string>(out var configuredEntries)
                                && !IpRestrictionRules.TryNormalizeEntries(configuredEntries, out var cleanedEntries))
                            {
                                needsRepair = true;
                                normalized[name] = cleanedEntries;
                                continue;
                            }
                            if (name == nameof(ListenIp) && value is JsonValue ipNode
                                && ipNode.TryGetValue<string>(out var configuredIp)
                                && !string.IsNullOrWhiteSpace(configuredIp)
                                && !IPAddress.TryParse(configuredIp, out _))
                            {
                                needsRepair = true;
                                continue;
                            }
                            if (name == nameof(PresetLifetimeHours))
                            {
                                if (value is not JsonArray presets
                                    || presets.Count > 5
                                    || presets.Any(item => item is not JsonValue presetNode
                                            || !presetNode.TryGetValue<int>(out var preset)
                                            || preset is < 1 or > 87600))
                                {
                                    needsRepair = true;
                                    continue;
                                }
                            }
                            normalized[name] = value?.DeepClone();
                        }
                        var iconData = ReadString(normalized, nameof(ClientIconData));
                        var iconMimeType = ReadString(normalized, nameof(ClientIconMimeType));
                        if (!AppIconAssets.TryDecode(iconData, iconMimeType, out _))
                        {
                            normalized[nameof(ClientIconData)] = JsonValue.Create(string.Empty);
                            normalized[nameof(ClientIconMimeType)] = JsonValue.Create(string.Empty);
                            needsRepair = true;
                        }
                        if (CorrectMutuallyExclusiveFlags(normalized)) needsRepair = true;
                    }
                    else
                    {
                        needsRepair = true;
                    }
                    settings = JsonSerializer.Deserialize<AppSettings>(normalized, JsonOptions) ?? defaults;
                }
                else
                {
                    settings = new AppSettings();
                }
            }
            catch
            {
                settings = new AppSettings();
                needsRepair = true;
            }

            if (needsRepair && !confirmRepair())
                throw new ConfigurationRepairDeclinedException();

            var canonicalBytes = Serialize(settings);
            if (originalBytes is null || !originalBytes.SequenceEqual(canonicalBytes))
                File.WriteAllBytes(FilePath, canonicalBytes);

            return (settings, Fingerprint(canonicalBytes));
        }

        private static bool IsOptionalInteger(JsonNode? node, int minimum, int maximum)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;
            if (text.Length == 0) return true;
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number >= minimum && number <= maximum;
        }

        private static bool TryGetBooleanString(JsonValue value, out bool enabled)
        {
            if (value.TryGetValue<string>(out var text) && bool.TryParse(text, out enabled)) return true;
            enabled = false;
            return false;
        }

        private static string ReadString(JsonObject settings, string name) =>
            settings[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

        private static bool CorrectMutuallyExclusiveFlags(JsonObject settings)
        {
            var corrected = false;
            foreach (var group in MutuallyExclusiveBooleanGroups)
            {
                var enabledAlready = false;
                foreach (var name in group)
                {
                    if (settings[name] is not JsonValue value || !TryGetBooleanString(value, out var enabled) || !enabled)
                        continue;
                    if (!enabledAlready)
                    {
                        enabledAlready = true;
                        continue;
                    }
                    settings[name] = JsonValue.Create("false");
                    corrected = true;
                }
            }
            return corrected;
        }

        public void Save()
        {
            File.WriteAllBytes(FilePath, Serialize(this));
        }

        public static string GetFileFingerprint() => File.Exists(FilePath)
            ? Fingerprint(File.ReadAllBytes(FilePath))
            : "MISSING";

        public static string ResolveStoragePath(string configuredPath)
        {
            var path = string.IsNullOrWhiteSpace(configuredPath) ? "/" : configuredPath.Trim();
            if (path == "/") return Path.Combine(AppContext.BaseDirectory, "storage");
            return Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(path, AppContext.BaseDirectory);
        }

        public static bool TryEnsureStorageAccessible(string configuredPath, out string error)
        {
            string? probePath = null;
            try
            {
                var directory = ResolveStoragePath(configuredPath);
                Directory.CreateDirectory(directory);
                probePath = Path.Combine(directory, $".relayer-write-check-{Guid.NewGuid():N}.tmp");
                File.WriteAllBytes(probePath, [0x46, 0x50]);
                using (var stream = new FileStream(probePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    if (stream.ReadByte() != 0x46) throw new IOException("Unable to read from the storage directory.");
                    stream.Position = 1;
                    stream.WriteByte(0x52);
                    stream.Flush(true);
                }
                File.Delete(probePath);
                probePath = null;
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (probePath is not null)
                {
                    try { File.Delete(probePath); } catch { }
                }
            }
        }

        private static byte[] Serialize(AppSettings settings) =>
            JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);

        private static string Fingerprint(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static class AppIconAssets
    {
        private const string ResourceName = "FrostPeak.Relayer.relayer.ico";
        private const int MaximumClientIconBytes = 8 * 1024 * 1024;
        private const int MaximumIconDimension = 4096;
        private static readonly byte[] DefaultIconBytes = LoadResourceBytes(ResourceName);

        public static byte[] GetDefaultIconBytes() => DefaultIconBytes;

        internal static byte[] LoadResourceBytes(string resourceName)
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"The embedded icon resource '{resourceName}' is missing.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }

        public static (byte[] Bytes, string MimeType) ResolveWebIcon(AppSettings settings)
        {
            if (TryDecode(settings.ClientIconData, settings.ClientIconMimeType, out var custom)
                && custom.Length > 0)
                return (custom, settings.ClientIconMimeType);
            return (DefaultIconBytes, "image/x-icon");
        }

        public static bool TryDecode(string data, string mimeType, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (data.Length == 0 && mimeType.Length == 0) return true;
            if (data.Length == 0 || data.Length > ((MaximumClientIconBytes + 2) / 3 * 4)) return false;

            try
            {
                bytes = Convert.FromBase64String(data);
                if (bytes.Length is 0 or > MaximumClientIconBytes)
                {
                    bytes = Array.Empty<byte>();
                    return false;
                }
                if (string.Equals(mimeType, "image/png", StringComparison.Ordinal))
                {
                    if (IsValidPng(bytes)) return true;
                }
                else if (string.Equals(mimeType, "image/x-icon", StringComparison.Ordinal))
                {
                    if (IsValidIco(bytes)) return true;
                }
            }
            catch
            {
                bytes = Array.Empty<byte>();
                return false;
            }
            bytes = Array.Empty<byte>();
            return false;
        }

        private static bool IsValidPng(ReadOnlySpan<byte> bytes)
        {
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (bytes.Length < 33 || !bytes.StartsWith(signature)) return false;

            var headerLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
            if (headerLength != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)) return false;

            var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            if (width is 0 or > MaximumIconDimension || height is 0 or > MaximumIconDimension) return false;

            var offset = 33;
            var hasDataChunk = false;
            while (offset <= bytes.Length - 12)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
                var type = bytes.Slice(offset + 4, 4);
                var nextOffset = (ulong)offset + 12UL + length;
                if (nextOffset > (ulong)bytes.Length) return false;
                if (type.SequenceEqual("IDAT"u8)) hasDataChunk = true;
                if (type.SequenceEqual("IEND"u8)) return hasDataChunk && length == 0;
                offset = (int)nextOffset;
            }
            return false;
        }

        private static bool IsValidIco(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 22) return false;
            var reserved = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(0, 2));
            var iconType = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(2, 2));
            var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(4, 2));
            if (reserved != 0 || iconType != 1 || count == 0) return false;

            var directoryEnd = 6 + count * 16;
            if (bytes.Length < directoryEnd) return false;

            for (var index = 0; index < count; index++)
            {
                var entry = bytes.Slice(6 + index * 16, 16);
                var bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(8, 4));
                var imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(12, 4));
                if (bytesInRes == 0 || imageOffset < (uint)directoryEnd
                    || (ulong)imageOffset + bytesInRes > (ulong)bytes.Length)
                {
                    return false;
                }

                var payload = bytes.Slice((int)imageOffset, (int)bytesInRes);
                ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
                if (payload.StartsWith(pngSignature))
                {
                    if (!IsValidPng(payload)) return false;
                    continue;
                }

                if (payload.Length < 12) return false;
                var dibSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(0, 4));
                if (dibSize < 12 || dibSize > (uint)payload.Length) return false;
                if (dibSize >= 40 && payload.Length >= 16)
                {
                    var dibWidth = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
                    var dibHeight = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
                    if (dibWidth is <= 0 or > MaximumIconDimension || dibHeight == 0
                        || Math.Abs((long)dibHeight) > MaximumIconDimension * 2L)
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}

#if !RELAYER_CORE
namespace FrostPeak.Relayer.Localization
{
    internal static class DesktopText
    {
        public static string CurrentLanguage { get; set; } = "zh-CN";

        private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Catalog =
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["zh-CN"] = new Dictionary<string, string>
                {
                    ["settings"] = "设置", ["help"] = "帮助", ["about"] = "关于",
                    ["aboutTitle"] = "\u5173\u4e8e FrostPeak Relayer",
                    ["restart"] = "重启", ["exit"] = "退出", ["autoStart"] = "开机自启动",
                    ["language"] = "语言",
                    ["save"] = "保存", ["close"] = "关闭", ["storagePath"] = "存储目录", ["browse"] = "浏览…",
                    ["resetStoragePath"] = "重置为默认路径", ["resetStoragePathTitle"] = "重置确认",
                    ["resetStoragePathPrompt"] = "是否确定将该项重置为默认值？",
                    ["maxFileSize"] = "\u6700\u5927\u6587\u4ef6\u5927\u5c0f",
                    ["maxFileSizeHint"] = "100（单位使用 MB，进制为 1024）",
                    ["maxLifetime"] = "最大有效期",
                    ["maxLifetimeHint"] = "168（单位使用 h）",
                    ["allowCustomLifetime"] = "允许访客自定义有效期",
                    ["presetLifetimes"] = "访客可选有效期（小于最大有效期）",
                    ["webDisplayName"] = "自定义名称",
                    ["discardTitle"] = "放弃操作", ["discardBody"] = "如果不保存，你的修改将不会生效。",
                    ["discardChanges"] = "放弃修改", ["returnToSettings"] = "返回",
                    ["customDownloadAddress"] = "自定义下载地址",
                    ["customDownloadAddressHelp"] = "无论访客使用什么地址访问，下载链接始终显示为自定义的地址。\r\n可以填入反代地址及路径。",
                    ["customDownloadAddressHint"] = "结尾不要有“/”，留空则使用当前访问地址",
                    ["listenIp"] = "监听 IP", ["port"] = "监听端口", ["portHint"] = "默认48000，允许1~65535",
                    ["invalidListenIp"] = "监听 IP 格式无效。请输入 IPv4 或 IPv6 地址，或留空使用 0.0.0.0。",
                    ["restartPrompt"] = "设置更改将在重启后生效。",
                    ["directoryWarningTitle"] = "目录问题",
                    ["directoryWarningBody"] = "目标存储地址的可读写性未能通过检测，是否继续保存？",
                    ["continueSave"] = "确定", ["checkAgain"] = "再检查一次",
                    ["pendingChanges"] = "待重启",
                    ["confirmServiceInterruption"] = "这将会中断服务，是否确定？",
                    ["yes"] = "是", ["no"] = "否", ["ok"] = "确定",
                    ["configErrorTitle"] = "配置错误",
                    ["configErrorBody"] = "发现不正确的配置，是否修正（会保留可正常读取的配置）",
                    ["repairYes"] = "确定", ["repairNo"] = "退出",
                    ["alreadyRunning"] = "Relayer已在运行",
                    ["alreadyRunningAcknowledge"] = "我知道了",
                    ["restartFailed"] = "无法发起重启，请手动退出重新运行。",
                    ["startAfterRestartFailed"] = "无法启动Relayer，请手动运行。",
                    ["simplifiedChinese"] = "简体中文",
                    ["english"] = "English",
                    ["russian"] = "Русский",
                    ["traditionalChinese"] = "繁體中文",
                    ["useDeduplication"] = "使用去重",
                    ["deduplicationHelp"] = "识别并合并相同文件，仅对新上传生效",
                    ["allowCustomDownloadCount"] = "\u5141\u8bb8\u8bbf\u5ba2\u81ea\u5b9a\u4e49\u4e0b\u8f7d\u6b21\u6570",
                    ["maxUploadSpeed"] = "\u9650\u5236\u5355\u6b21\u4e0a\u4f20\u7684\u6700\u5927\u901f\u5ea6",
                    ["maxUploadSpeedHint"] = "\u7559\u7a7a\u62160\u5219\u4e0d\u9650\u901f\uff0c\u4f7f\u7528Mbps",
                    ["enableChunkedUpload"] = "\u542f\u7528\u5206\u7247\u4e0a\u4f20",
                    ["maxConcurrentUploads"] = "\u5355\u6b21\u4f1a\u8bdd\u5141\u8bb8\u7684\u6700\u5927\u5e76\u53d1\u4e0a\u4f20",
                    ["maxConcurrentUploadsHint"] = "2\uff08\u4e0d\u8d85\u8fc710\uff09",
                    ["maxDownloadSpeed"] = "\u9650\u5236\u5355\u4e2a\u4e0b\u8f7d\u7684\u6700\u5927\u901f\u5ea6",
                    ["maxDownloadSpeedHint"] = "留空或0则不限速，使用Mbps",
                    ["maxConcurrentDownloads"] = "限制单个链接同时下载数量",
                    ["maxConcurrentDownloadsHint"] = "留空或0则不限制",
                    ["ipRestriction"] = "\u0049\u0050\u9650\u5236",
                    ["customCss"] = "\u81ea\u5b9a\u4e49css",
                    ["customScript"] = "\u81ea\u5b9a\u4e49js",
                    ["clientIcon"] = "\u81ea\u5b9a\u4e49\u8bbf\u5ba2\u9875favicon\uff08\u652f\u6301ico\u548cpng\uff09",
                    ["browseClientIcon"] = "\u6d4f\u89c8",
                    ["restoreDefaultClientIcon"] = "\u6062\u590d\u9ed8\u8ba4\u56fe\u6807",
                    ["clientIconFilter"] = "\u56fe\u6807\u6587\u4ef6 (*.ico;*.png)|*.ico;*.png|ICO \u56fe\u6807 (*.ico)|*.ico|PNG \u56fe\u7247 (*.png)|*.png",
                    ["invalidClientIcon"] = "\u56fe\u6807\u65e0\u6548\u6216\u8d85\u8fc7 8 MB\uff0c\u8bf7\u9009\u62e9\u6709\u6548\u7684 ICO \u6216 PNG \u56fe\u7247\u3002",
                    ["customIconSelected"] = "\u5df2\u9009\u62e9\u81ea\u5b9a\u4e49\u5ba2\u6237\u7aef\u56fe\u6807",
                    ["defaultIconSelected"] = "\u5f53\u524d\u4f7f\u7528\u9ed8\u8ba4\u5ba2\u6237\u7aef\u56fe\u6807",
                    ["ipRestrictionDisabled"] = "\u7981\u7528",
                    ["ipRestrictionWhitelist"] = "\u767d\u540d\u5355",
                    ["ipRestrictionBlacklist"] = "\u9ed1\u540d\u5355",
                    ["ipRestrictionHint"] = "\u53ef\u8f93\u5165\u4efb\u610f\u6709\u6548IP\uff0c\u4e5f\u53ef\u8f93\u5165\u8303\u56f4\uff0c\u4f8b\u5982192.168.1.1~255\uff0c\u4e00\u884c\u4e00\u4e2a\u89c4\u5219\u3002\u5982\u679c\u4f60\u6b63\u5728\u4f7f\u7528CDN\u6216\u53cd\u4ee3\uff0c\u4e0d\u5efa\u8bae\u4f7f\u7528IP\u9650\u5236\u529f\u80fd\u3002",
                    ["invalidIpRule"] = "\u5305\u542b\u65e0\u6548IP\u5730\u5740\u6216\u8303\u56f4\uff0c\u8bf7\u4fee\u6b63\u540e\u518d\u4fdd\u5b58\u3002",
                    ["title"] = "FrostPeak Relayer"
                },
                ["en"] = new Dictionary<string, string>
                {
                    ["settings"] = "Settings", ["help"] = "Help", ["about"] = "About",
                    ["aboutTitle"] = "About FrostPeak Relayer",
                    ["restart"] = "Restart", ["exit"] = "Exit", ["autoStart"] = "Start with Windows",
                    ["language"] = "Language", ["save"] = "Save", ["close"] = "Close",
                    ["storagePath"] = "Storage directory", ["browse"] = "Browse...",
                    ["resetStoragePath"] = "Reset to default path", ["resetStoragePathTitle"] = "Confirm reset",
                    ["resetStoragePathPrompt"] = "Reset this item to its default value?",
                    ["maxFileSize"] = "Maximum file size", ["maxFileSizeHint"] = "100 (MB, base 1024)",
                    ["maxLifetime"] = "Maximum lifetime", ["maxLifetimeHint"] = "168 (h)",
                    ["allowCustomLifetime"] = "Allow visitors to choose a custom lifetime",
                    ["presetLifetimes"] = "Visitor lifetime options (less than the maximum)",
                    ["webDisplayName"] = "Custom Web name",
                    ["discardTitle"] = "Discard changes", ["discardBody"] = "Your changes will not take effect if you do not save.",
                    ["discardChanges"] = "Discard changes", ["returnToSettings"] = "Return",
                    ["customDownloadAddress"] = "Custom download address",
                    ["customDownloadAddressHelp"] = "Download links always use this custom address, no matter how visitors access the page.\r\nA reverse proxy address and path can be entered.",
                    ["customDownloadAddressHint"] = "Do not end with '/'. Leave blank to use the current address.",
                    ["listenIp"] = "Listen IP", ["port"] = "Listen port", ["portHint"] = "Default 48000, range 1–65535",
                    ["invalidListenIp"] = "Invalid listen IP. Enter an IPv4 or IPv6 address, or leave it blank to use 0.0.0.0.",
                    ["restartPrompt"] = "Settings changes will take effect after restart.",
                    ["directoryWarningTitle"] = "Directory issue",
                    ["directoryWarningBody"] = "The target storage directory did not pass the read/write check. Continue saving?",
                    ["continueSave"] = "Continue", ["checkAgain"] = "Check again",
                    ["pendingChanges"] = "Restart pending",
                    ["confirmServiceInterruption"] = "This will interrupt the service. Are you sure?",
                    ["yes"] = "Yes", ["no"] = "No", ["ok"] = "OK",
                    ["configErrorTitle"] = "Configuration error",
                    ["configErrorBody"] = "An invalid configuration was found. Correct it while keeping readable settings?",
                    ["repairYes"] = "Yes", ["repairNo"] = "Exit",
                    ["alreadyRunning"] = "Relayer is already running.",
                    ["alreadyRunningAcknowledge"] = "Got it",
                    ["restartFailed"] = "Unable to initiate a restart. Please exit and start Relayer manually.",
                    ["startAfterRestartFailed"] = "Unable to start Relayer. Please run it manually.",
                    ["simplifiedChinese"] = "简体中文", ["english"] = "English",
                    ["russian"] = "Русский", ["traditionalChinese"] = "繁體中文",
                    ["useDeduplication"] = "Use deduplication",
                    ["deduplicationHelp"] = "Identify and merge identical files. Applies only to new uploads.",
                    ["allowCustomDownloadCount"] = "Allow visitors to set a download limit",
                    ["maxUploadSpeed"] = "Limit maximum speed per upload",
                    ["maxUploadSpeedHint"] = "Blank or 0 means unlimited, in Mbps",
                    ["enableChunkedUpload"] = "Enable chunked uploads",
                    ["maxConcurrentUploads"] = "Maximum concurrent uploads per session",
                    ["maxConcurrentUploadsHint"] = "2 (up to 10)",
                    ["maxDownloadSpeed"] = "Limit maximum speed per download",
                    ["maxDownloadSpeedHint"] = "Blank or 0 means unlimited, in Mbps",
                    ["maxConcurrentDownloads"] = "Limit simultaneous downloads per link",
                    ["maxConcurrentDownloadsHint"] = "Blank or 0 means unlimited",
                    ["ipRestriction"] = "IP restriction",
                    ["customCss"] = "Custom css",
                    ["customScript"] = "Custom JS",
                    ["clientIcon"] = "Custom visitor page favicon (ICO and PNG supported)",
                    ["browseClientIcon"] = "Browse",
                    ["restoreDefaultClientIcon"] = "Restore default icon",
                    ["clientIconFilter"] = "Icon files (*.ico;*.png)|*.ico;*.png|ICO icon (*.ico)|*.ico|PNG image (*.png)|*.png",
                    ["invalidClientIcon"] = "The icon is invalid or exceeds 8 MB. Choose a valid ICO or PNG image.",
                    ["customIconSelected"] = "Custom client icon selected",
                    ["defaultIconSelected"] = "Using the default client icon",
                    ["ipRestrictionDisabled"] = "Disabled",
                    ["ipRestrictionWhitelist"] = "Whitelist",
                    ["ipRestrictionBlacklist"] = "Blacklist",
                    ["ipRestrictionHint"] = "Enter any valid IP address or range, e.g. 192.168.1.1~255, one rule per line. If you are using a CDN or reverse proxy, IP restrictions are not recommended.",
                    ["invalidIpRule"] = "The list contains an invalid IP address or range. Correct it before saving.",
                    ["title"] = "FrostPeak Relayer"
                },
                ["ru"] = new Dictionary<string, string>
                {
                    ["settings"] = "Настройки", ["help"] = "Справка", ["about"] = "О программе",
                    ["aboutTitle"] = "\u041e \u043f\u0440\u043e\u0433\u0440\u0430\u043c\u043c\u0435 FrostPeak Relayer",
                    ["restart"] = "Перезапустить", ["exit"] = "Выход", ["autoStart"] = "Запускать с Windows",
                    ["language"] = "Язык", ["save"] = "Сохранить", ["close"] = "Закрыть",
                    ["storagePath"] = "Папка хранения", ["browse"] = "Обзор...",
                    ["resetStoragePath"] = "Сбросить путь по умолчанию", ["resetStoragePathTitle"] = "Подтверждение сброса",
                    ["resetStoragePathPrompt"] = "Сбросить этот параметр до значения по умолчанию?",
                    ["maxFileSize"] = "\u041c\u0430\u043a\u0441\u0438\u043c\u0430\u043b\u044c\u043d\u044b\u0439 \u0440\u0430\u0437\u043c\u0435\u0440 \u0444\u0430\u0439\u043b\u0430", ["maxFileSizeHint"] = "100 (МБ, основание 1024)",
                    ["maxLifetime"] = "Максимальный срок хранения", ["maxLifetimeHint"] = "168 (ч)",
                    ["allowCustomLifetime"] = "Разрешить посетителям выбирать срок хранения",
                    ["presetLifetimes"] = "Доступные посетителям сроки (меньше максимального)",
                    ["webDisplayName"] = "Название в Web",
                    ["discardTitle"] = "Отменить изменения", ["discardBody"] = "Без сохранения изменения не вступят в силу.",
                    ["discardChanges"] = "Отменить изменения", ["returnToSettings"] = "Вернуться",
                    ["customDownloadAddress"] = "Пользовательский адрес загрузки",
                    ["customDownloadAddressHelp"] = "Ссылки на загрузку всегда используют этот адрес, независимо от того, как посетитель открыл страницу.\r\nМожно указать адрес и путь обратного прокси.",
                    ["customDownloadAddressHint"] = "Не добавляйте '/' в конце. Оставьте пустым, чтобы использовать текущий адрес.",
                    ["listenIp"] = "IP для прослушивания", ["port"] = "Порт для прослушивания", ["portHint"] = "По умолчанию 48000, диапазон 1–65535",
                    ["invalidListenIp"] = "Неверный IP-адрес прослушивания. Укажите IPv4 или IPv6 либо оставьте поле пустым для 0.0.0.0.",
                    ["restartPrompt"] = "Изменения настроек вступят в силу после перезапуска.",
                    ["directoryWarningTitle"] = "Проблема с папкой",
                    ["directoryWarningBody"] = "Проверка чтения и записи целевой папки хранения не пройдена. Продолжить сохранение?",
                    ["continueSave"] = "Продолжить", ["checkAgain"] = "Проверить ещё раз",
                    ["pendingChanges"] = "Ожидается перезапуск",
                    ["confirmServiceInterruption"] = "Это прервёт работу службы. Продолжить?",
                    ["yes"] = "Да", ["no"] = "Нет", ["ok"] = "ОК",
                    ["configErrorTitle"] = "Ошибка конфигурации",
                    ["configErrorBody"] = "Обнаружена неверная конфигурация. Исправить её, сохранив корректные параметры?",
                    ["repairYes"] = "Да", ["repairNo"] = "Выход",
                    ["alreadyRunning"] = "Relayer уже запущен.",
                    ["alreadyRunningAcknowledge"] = "Понятно",
                    ["restartFailed"] = "Не удалось выполнить перезапуск. Закройте программу и запустите её вручную.",
                    ["startAfterRestartFailed"] = "Не удалось запустить Relayer. Запустите программу вручную.",
                    ["simplifiedChinese"] = "简体中文", ["english"] = "English",
                    ["russian"] = "Русский", ["traditionalChinese"] = "繁體中文",
                    ["useDeduplication"] = "Использовать дедупликацию",
                    ["deduplicationHelp"] = "Находит и объединяет одинаковые файлы. Действует только для новых загрузок.",
                    ["allowCustomDownloadCount"] = "\u0420\u0430\u0437\u0440\u0435\u0448\u0438\u0442\u044c \u043f\u043e\u0441\u0435\u0442\u0438\u0442\u0435\u043b\u044f\u043c \u0437\u0430\u0434\u0430\u0432\u0430\u0442\u044c \u043b\u0438\u043c\u0438\u0442 \u0441\u043a\u0430\u0447\u0438\u0432\u0430\u043d\u0438\u0439",
                    ["maxUploadSpeed"] = "\u041e\u0433\u0440\u0430\u043d\u0438\u0447\u0438\u0442\u044c \u043c\u0430\u043a\u0441\u0438\u043c\u0430\u043b\u044c\u043d\u0443\u044e \u0441\u043a\u043e\u0440\u043e\u0441\u0442\u044c \u043e\u0434\u043d\u043e\u0439 \u0437\u0430\u0433\u0440\u0443\u0437\u043a\u0438",
                    ["maxUploadSpeedHint"] = "\u041f\u0443\u0441\u0442\u043e \u0438\u043b\u0438 0 \u2014 \u0431\u0435\u0437 \u043e\u0433\u0440\u0430\u043d\u0438\u0447\u0435\u043d\u0438\u0439, \u0432 Mbps",
                    ["enableChunkedUpload"] = "\u0412\u043a\u043b\u044e\u0447\u0438\u0442\u044c \u0437\u0430\u0433\u0440\u0443\u0437\u043a\u0443 \u0447\u0430\u0441\u0442\u044f\u043c\u0438",
                    ["maxConcurrentUploads"] = "\u041c\u0430\u043a\u0441\u0438\u043c\u0443\u043c \u043e\u0434\u043d\u043e\u0432\u0440\u0435\u043c\u0435\u043d\u043d\u044b\u0445 \u0437\u0430\u0433\u0440\u0443\u0437\u043e\u043a \u0432 \u0441\u0435\u0430\u043d\u0441\u0435",
                    ["maxConcurrentUploadsHint"] = "2 (\u043d\u0435 \u0431\u043e\u043b\u0435\u0435 10)",
                    ["maxDownloadSpeed"] = "\u041e\u0433\u0440\u0430\u043d\u0438\u0447\u0438\u0442\u044c \u043c\u0430\u043a\u0441\u0438\u043c\u0430\u043b\u044c\u043d\u0443\u044e \u0441\u043a\u043e\u0440\u043e\u0441\u0442\u044c \u043e\u0434\u043d\u043e\u0439 \u0437\u0430\u0433\u0440\u0443\u0437\u043a\u0438",
                    ["maxDownloadSpeedHint"] = "Пусто или 0 — без ограничений, в Mbps",
                    ["maxConcurrentDownloads"] = "Ограничить число загрузок по одной ссылке",
                    ["maxConcurrentDownloadsHint"] = "Пусто или 0 — без ограничений",
                    ["ipRestriction"] = "\u041e\u0433\u0440\u0430\u043d\u0438\u0447\u0435\u043d\u0438\u0435 IP",
                    ["customCss"] = "\u041f\u0440\u043e\u0438\u0437\u0432\u043e\u043b\u044c\u043d\u044b\u0439 css",
                    ["customScript"] = "\u041f\u0440\u043e\u0438\u0437\u0432\u043e\u043b\u044c\u043d\u044b\u0439 JS",
                    ["clientIcon"] = "\u0417\u043d\u0430\u0447\u043e\u043a favicon \u0441\u0442\u0440\u0430\u043d\u0438\u0446\u044b \u043f\u043e\u0441\u0435\u0442\u0438\u0442\u0435\u043b\u044f (ICO \u0438 PNG)",
                    ["browseClientIcon"] = "\u041e\u0431\u0437\u043e\u0440",
                    ["restoreDefaultClientIcon"] = "\u0418\u0441\u0445\u043e\u0434\u043d\u044b\u0439 \u0437\u043d\u0430\u0447\u043e\u043a",
                    ["clientIconFilter"] = "\u0424\u0430\u0439\u043b\u044b \u0437\u043d\u0430\u0447\u043a\u043e\u0432 (*.ico;*.png)|*.ico;*.png|\u0417\u043d\u0430\u0447\u043e\u043a ICO (*.ico)|*.ico|\u0418\u0437\u043e\u0431\u0440\u0430\u0436\u0435\u043d\u0438\u0435 PNG (*.png)|*.png",
                    ["invalidClientIcon"] = "\u0417\u043d\u0430\u0447\u043e\u043a \u043d\u0435\u0432\u0435\u0440\u0435\u043d \u0438\u043b\u0438 \u043f\u0440\u0435\u0432\u044b\u0448\u0430\u0435\u0442 8 \u041c\u0411. \u0412\u044b\u0431\u0435\u0440\u0438\u0442\u0435 \u043a\u043e\u0440\u0440\u0435\u043a\u0442\u043d\u044b\u0439 ICO-\u0438\u043b\u0438 PNG-\u0444\u0430\u0439\u043b.",
                    ["customIconSelected"] = "\u0412\u044b\u0431\u0440\u0430\u043d \u043f\u043e\u043b\u044c\u0437\u043e\u0432\u0430\u0442\u0435\u043b\u044c\u0441\u043a\u0438\u0439 \u0437\u043d\u0430\u0447\u043e\u043a",
                    ["defaultIconSelected"] = "\u0418\u0441\u043f\u043e\u043b\u044c\u0437\u0443\u0435\u0442\u0441\u044f \u0437\u043d\u0430\u0447\u043e\u043a \u043f\u043e \u0443\u043c\u043e\u043b\u0447\u0430\u043d\u0438\u044e",
                    ["ipRestrictionDisabled"] = "\u041e\u0442\u043a\u043b\u044e\u0447\u0435\u043d\u043e",
                    ["ipRestrictionWhitelist"] = "\u0411\u0435\u043b\u044b\u0439 \u0441\u043f\u0438\u0441\u043e\u043a",
                    ["ipRestrictionBlacklist"] = "\u0427\u0451\u0440\u043d\u044b\u0439 \u0441\u043f\u0438\u0441\u043e\u043a",
                    ["ipRestrictionHint"] = "\u0412\u0432\u0435\u0434\u0438\u0442\u0435 \u043b\u044e\u0431\u043e\u0439 \u0434\u043e\u043f\u0443\u0441\u0442\u0438\u043c\u044b\u0439 IP-\u0430\u0434\u0440\u0435\u0441 \u0438\u043b\u0438 \u0434\u0438\u0430\u043f\u0430\u0437\u043e\u043d, \u043d\u0430\u043f\u0440\u0438\u043c\u0435\u0440 192.168.1.1~255, \u043e\u0434\u043d\u043e \u043f\u0440\u0430\u0432\u0438\u043b\u043e \u0432 \u0441\u0442\u0440\u043e\u043a\u0435. \u0415\u0441\u043b\u0438 \u0432\u044b \u0438\u0441\u043f\u043e\u043b\u044c\u0437\u0443\u0435\u0442\u0435 CDN \u0438\u043b\u0438 \u043e\u0431\u0440\u0430\u0442\u043d\u044b\u0439 \u043f\u0440\u043e\u043a\u0441\u0438, IP-\u043e\u0433\u0440\u0430\u043d\u0438\u0447\u0435\u043d\u0438\u044f \u043d\u0435 \u0440\u0435\u043a\u043e\u043c\u0435\u043d\u0434\u0443\u044e\u0442\u0441\u044f.",
                    ["invalidIpRule"] = "\u0421\u043f\u0438\u0441\u043e\u043a \u0441\u043e\u0434\u0435\u0440\u0436\u0438\u0442 \u043d\u0435\u0434\u043e\u043f\u0443\u0441\u0442\u0438\u043c\u044b\u0439 IP-\u0430\u0434\u0440\u0435\u0441 \u0438\u043b\u0438 \u0434\u0438\u0430\u043f\u0430\u0437\u043e\u043d. \u0418\u0441\u043f\u0440\u0430\u0432\u044c\u0442\u0435 \u0435\u0433\u043e \u043f\u0435\u0440\u0435\u0434 \u0441\u043e\u0445\u0440\u0430\u043d\u0435\u043d\u0438\u0435\u043c.",
                    ["title"] = "FrostPeak Relayer"
                },
                ["zh-TW"] = new Dictionary<string, string>
                {
                    ["settings"] = "設定", ["help"] = "說明", ["about"] = "關於",
                    ["aboutTitle"] = "\u95dc\u65bc FrostPeak Relayer",
                    ["restart"] = "重新啟動", ["exit"] = "結束", ["autoStart"] = "開機時啟動",
                    ["language"] = "語言", ["save"] = "儲存", ["close"] = "關閉",
                    ["storagePath"] = "儲存目錄", ["browse"] = "瀏覽…",
                    ["resetStoragePath"] = "重設為預設路徑", ["resetStoragePathTitle"] = "重設確認",
                    ["resetStoragePathPrompt"] = "確定要將此項目重設為預設值嗎？",
                    ["maxFileSize"] = "\u6700\u5927\u6a94\u6848\u5927\u5c0f", ["maxFileSizeHint"] = "100（單位使用 MB，進位制為 1024）",
                    ["maxLifetime"] = "最長有效期", ["maxLifetimeHint"] = "168（單位使用 h）",
                    ["allowCustomLifetime"] = "允許訪客自訂有效期",
                    ["presetLifetimes"] = "訪客可選有效期（小於最長有效期）",
                    ["webDisplayName"] = "自訂名稱",
                    ["discardTitle"] = "放棄變更", ["discardBody"] = "若不儲存，變更將不會生效。",
                    ["discardChanges"] = "放棄變更", ["returnToSettings"] = "返回",
                    ["customDownloadAddress"] = "自訂下載地址",
                    ["customDownloadAddressHelp"] = "無論訪客使用什麼地址訪問，下載連結都會使用自訂地址。\r\n可以填入反向代理地址及路徑。",
                    ["customDownloadAddressHint"] = "結尾不要有「/」，留空則使用目前訪問地址",
                    ["listenIp"] = "監聽 IP", ["port"] = "監聽連接埠", ["portHint"] = "預設48000，允許1~65535",
                    ["invalidListenIp"] = "監聽 IP 格式無效。請輸入 IPv4 或 IPv6 位址，或留空使用 0.0.0.0。",
                    ["restartPrompt"] = "設定變更將於重新啟動後生效。",
                    ["directoryWarningTitle"] = "目錄問題",
                    ["directoryWarningBody"] = "目標儲存位置未通過讀寫檢查，是否仍要儲存？",
                    ["continueSave"] = "確定", ["checkAgain"] = "再檢查一次",
                    ["pendingChanges"] = "待重新啟動",
                    ["confirmServiceInterruption"] = "這將會中斷服務，是否確定？",
                    ["yes"] = "是", ["no"] = "否", ["ok"] = "確定",
                    ["configErrorTitle"] = "設定錯誤",
                    ["configErrorBody"] = "發現不正確的設定，是否修正（會保留可正常讀取的設定）",
                    ["repairYes"] = "確定", ["repairNo"] = "結束",
                    ["alreadyRunning"] = "Relayer已在執行",
                    ["alreadyRunningAcknowledge"] = "我知道了",
                    ["restartFailed"] = "無法發起重新啟動，請手動結束並重新執行。",
                    ["startAfterRestartFailed"] = "無法啟動 Relayer，請手動執行。",
                    ["simplifiedChinese"] = "简体中文", ["english"] = "English",
                    ["russian"] = "Русский", ["traditionalChinese"] = "繁體中文",
                    ["useDeduplication"] = "使用去重",
                    ["deduplicationHelp"] = "識別並合併相同檔案，僅對新上傳生效",
                    ["allowCustomDownloadCount"] = "\u5141\u8a31\u8a2a\u5ba2\u81ea\u8a02\u4e0b\u8f09\u6b21\u6578",
                    ["maxUploadSpeed"] = "\u9650\u5236\u55ae\u6b21\u4e0a\u50b3\u7684\u6700\u5927\u901f\u5ea6",
                    ["maxUploadSpeedHint"] = "\u7559\u7a7a\u62160\u5247\u4e0d\u9650\u901f\uff0c\u4f7f\u7528Mbps",
                    ["enableChunkedUpload"] = "\u555f\u7528\u5206\u7247\u4e0a\u50b3",
                    ["maxConcurrentUploads"] = "\u55ae\u6b21\u5de5\u4f5c\u968e\u6bb5\u5141\u8a31\u7684\u6700\u5927\u4e26\u884c\u4e0a\u50b3",
                    ["maxConcurrentUploadsHint"] = "2\uff08\u4e0d\u8d85\u904e10\uff09",
                    ["maxDownloadSpeed"] = "\u9650\u5236\u55ae\u4e00\u4e0b\u8f09\u7684\u6700\u5927\u901f\u5ea6",
                    ["maxDownloadSpeedHint"] = "留空或 0 則不限速，單位 Mbps",
                    ["maxConcurrentDownloads"] = "限制單一連結同時下載數量",
                    ["maxConcurrentDownloadsHint"] = "留空或 0 則不限制",
                    ["ipRestriction"] = "\u0049\u0050\u9650\u5236",
                    ["customCss"] = "\u81ea\u8a02css",
                    ["customScript"] = "\u81ea\u8a02js",
                    ["clientIcon"] = "\u81ea\u8a02\u8a2a\u5ba2\u9801 favicon\uff08\u652f\u63f4 ico \u548c png\uff09",
                    ["browseClientIcon"] = "\u700f\u89bd",
                    ["restoreDefaultClientIcon"] = "\u9084\u539f\u9810\u8a2d\u5716\u793a",
                    ["clientIconFilter"] = "\u5716\u793a\u6a94\u6848 (*.ico;*.png)|*.ico;*.png|ICO \u5716\u793a (*.ico)|*.ico|PNG \u5716\u7247 (*.png)|*.png",
                    ["invalidClientIcon"] = "\u5716\u793a\u7121\u6548\u6216\u8d85\u904e 8 MB\uff0c\u8acb\u9078\u64c7\u6709\u6548\u7684 ICO \u6216 PNG \u5716\u7247\u3002",
                    ["customIconSelected"] = "\u5df2\u9078\u64c7\u81ea\u8a02\u5ba2\u6236\u7aef\u5716\u793a",
                    ["defaultIconSelected"] = "\u76ee\u524d\u4f7f\u7528\u9810\u8a2d\u5ba2\u6236\u7aef\u5716\u793a",
                    ["ipRestrictionDisabled"] = "\u505c\u7528",
                    ["ipRestrictionWhitelist"] = "\u767d\u540d\u55ae",
                    ["ipRestrictionBlacklist"] = "\u9ed1\u540d\u55ae",
                    ["ipRestrictionHint"] = "\u53ef\u8f38\u5165\u4efb\u610f\u6709\u6548IP\uff0c\u4e5f\u53ef\u8f38\u5165\u7bc4\u570d\uff0c\u4f8b\u5982192.168.1.1~255\uff0c\u4e00\u884c\u4e00\u500b\u898f\u5247\u3002\u5982\u679c\u4f60\u6b63\u5728\u4f7f\u7528CDN\u6216\u53cd\u4ee3\uff0c\u4e0d\u5efa\u8b70\u4f7f\u7528IP\u9650\u5236\u529f\u80fd\u3002",
                    ["invalidIpRule"] = "\u5305\u542b\u7121\u6548IP\u4f4d\u5740\u6216\u7bc4\u570d\uff0c\u8acb\u4fee\u6b63\u5f8c\u518d\u5132\u5b58\u3002",
                    ["title"] = "FrostPeak Relayer"
                }
            };

        public static IReadOnlyList<string> SupportedLanguages { get; } = ["en", "ru", "zh-CN", "zh-TW"];

        public static string GetLanguageName(string language) => language switch
        {
            "en" => "English", "ru" => "Русский", "zh-CN" => "简体中文", "zh-TW" => "繁體中文", _ => "English"
        };

        public static string Get(string key, string? language = null)
        {
            language ??= CurrentLanguage;
            return Catalog.TryGetValue(language, out var strings) && strings.TryGetValue(key, out var value)
                ? value
                : Catalog["en"][key];
        }
    }

}
#endif

namespace FrostPeak.Relayer.Web
{
    using FrostPeak.Relayer.Configuration;

    internal sealed record IpRestrictionPolicy(string Mode, IpAddressRange[] Entries)
    {
        public bool Allows(IPAddress? address)
        {
            if (string.Equals(Mode, "disabled", StringComparison.OrdinalIgnoreCase)) return true;
            var matches = address is not null && Entries.Any(range => range.Contains(address));
            return string.Equals(Mode, "whitelist", StringComparison.OrdinalIgnoreCase) ? matches : !matches;
        }
    }

    internal sealed record WebUploadPolicy(long MaxFileBytes, int MaxLifetimeHours, bool AllowCustomLifetime,
        int[] PresetLifetimeHours, string BrandName, string CustomDownloadAddress, bool DeduplicateNewUploads,
        int? MaxUploadSpeedMbps, bool EnableChunkedUpload, int MaxConcurrentUploads, int? MaxDownloadSpeedMbps,
        int? MaxConcurrentDownloads, bool AllowCustomDownloadCount,
        IpRestrictionPolicy IpRestriction, bool EnableCustomCss, string CustomCss,
    bool EnableCustomScript, string CustomScript, byte[] ClientIconBytes, string ClientIconMimeType)
    {
        public int[] VisitorLifetimeOptions => AllowCustomLifetime
            ? Array.Empty<int>()
            : PresetLifetimeHours.Append(MaxLifetimeHours).Distinct().OrderBy(hours => hours).ToArray();
    }

    internal sealed class UploadInitRequest
    {
        public string RequestId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public int LifetimeHours { get; set; }
        public int? DownloadCount { get; set; }
        public long ChunkSize { get; set; }
    }

    internal sealed class UploadSession(string id, string token, string filePath, string fileName,
        long fileSize, long chunkSize, int lifetimeHours, int? maxDownloadCount, int chunkCount)
    {
        public string Id { get; } = id;
        public string Token { get; } = token;
        public string FilePath { get; } = filePath;
        public string FileName { get; } = fileName;
        public long FileSize { get; } = fileSize;
        public long ChunkSize { get; } = chunkSize;
        public int LifetimeHours { get; } = lifetimeHours;
        public int? MaxDownloadCount { get; } = maxDownloadCount;
        public int ChunkCount { get; } = chunkCount;
        public HashSet<int> AcceptedChunks { get; } = new();
        public object SyncRoot { get; } = new();
        private readonly Dictionary<int, (SemaphoreSlim Gate, int Refs)> _chunkGates = new();
        private bool _throttleDisposed;
        public SemaphoreSlim CompletionGate { get; } = new(1, 1);
        public SemaphoreSlim ThrottleGate { get; } = new(1, 1);
        public Stopwatch ThrottleClock { get; } = Stopwatch.StartNew();
        public long ThrottledBytes { get; set; }
        public bool ThrottleStarted { get; set; }
        public int ActiveRequests;
        private long _lastActivityUtcTicks = DateTime.UtcNow.Ticks;
        public DateTime LastActivityUtc
        {
            get => new(Interlocked.Read(ref _lastActivityUtcTicks), DateTimeKind.Utc);
            set => Interlocked.Exchange(ref _lastActivityUtcTicks, value.ToUniversalTime().Ticks);
        }
        public bool Finalizing { get; set; }
        public ShareFile? Result { get; set; }

        public SemaphoreSlim AcquireChunkGate(int index)
        {
            lock (SyncRoot)
            {
                if (!_chunkGates.TryGetValue(index, out var entry))
                    entry = (new SemaphoreSlim(1, 1), 0);
                entry.Refs++;
                _chunkGates[index] = entry;
                return entry.Gate;
            }
        }

        public void ReleaseChunkGate(int index, SemaphoreSlim gate)
        {
            lock (SyncRoot)
            {
                if (!_chunkGates.TryGetValue(index, out var entry) || !ReferenceEquals(entry.Gate, gate))
                    return;
                entry.Refs--;
                if (entry.Refs <= 0)
                {
                    _chunkGates.Remove(index);
                    gate.Dispose();
                }
                else
                {
                    _chunkGates[index] = entry;
                }
            }
        }

        public void DisposeThrottleGate()
        {
            lock (SyncRoot)
            {
                if (_throttleDisposed) return;
                _throttleDisposed = true;
            }
            ThrottleGate.Dispose();
        }
    }

    internal sealed class RelayerWebHost
    {
        private const long RequestOverheadBytes = 1024 * 1024;
        private const int UploadChunkSize = 2 * 1024 * 1024;
        private static readonly TimeSpan UploadSessionIdleLifetime = TimeSpan.FromHours(4);
        private readonly ConcurrentDictionary<string, UploadSession> _uploadSessions = new(StringComparer.Ordinal);
        private readonly object _uploadSessionsSync = new();
        private IHost? _host;
        private ShareRepository? _repository;
        private CancellationTokenSource? _cleanupCancellation;
        private Task? _cleanupTask;

        private const string HomePage = """
<!doctype html>
<html lang="zh-CN" data-theme="system">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <meta name="color-scheme" content="light dark">
  <link rel="icon" href="/favicon.ico">
  <title>FrostPeak Relayer</title>
  <style>
    :root {
      color-scheme: light;
      --page: #f1f0ec; --panel: #fbfaf7; --record: #fbfaf7; --ink: #27323a; --muted: #727a7d;
      --line: #d8d9d4; --soft: #e8eceb; --accent: #526c78; --accent-hover: #435c68;
      --drop: #f7f7f3; --toast: #2e3b40; --toast-ink: #fbfaf7; --error: #985d4e;
      --button: #526c78; --button-hover: #435c68; --button-ink: #fff;
    }
    :root[data-theme="dark"] {
      color-scheme: dark;
      --page: #111214; --panel: #292a2d; --record: #292a2d; --ink: #e6e7e2; --muted: #a6adad;
      --line: #444c4e; --soft: #353e41; --accent: #9db5bd; --accent-hover: #b2c6cc;
      --drop: #292a2d; --toast: #e6e7e2; --toast-ink: #27323a; --error: #efb2a7;
      --button: #536f7b; --button-hover: #66838e; --button-ink: #f5f6f3;
    }
    @media (prefers-color-scheme: dark) {
      :root[data-theme="system"] {
        color-scheme: dark;
        --page: #111214; --panel: #292a2d; --record: #292a2d; --ink: #e6e7e2; --muted: #a6adad;
        --line: #444c4e; --soft: #353e41; --accent: #9db5bd; --accent-hover: #b2c6cc;
        --drop: #292a2d; --toast: #e6e7e2; --toast-ink: #27323a; --error: #efb2a7;
        --button: #536f7b; --button-hover: #66838e; --button-ink: #f5f6f3;
      }
    }
    * { box-sizing: border-box; }
    body {
      margin: 0; min-height: 100vh; background: var(--page); color: var(--ink);
      font-family: "Segoe UI", "Microsoft YaHei UI", Arial, sans-serif; font-size: 15px;
    }
    button { font: inherit; color: inherit; border-radius: 8px; }
    input { font: inherit; color: var(--ink); background: var(--panel); border: 1px solid var(--line); border-radius: 8px; }
    .topbar {
      width: min(100% - 48px, 1040px); height: 76px; margin: 0 auto;
      display: flex; align-items: center; justify-content: space-between;
    }
    .brand { color: var(--ink); font-size: 18px; letter-spacing: .01em; }
    .brand b { font-weight: 700; }
    .toolbar { display: flex; align-items: center; gap: 10px; }
    .language-control { position: relative; }
    .icon-button { 
      min-width: 42px; height: 40px; padding: 0 10px; display: inline-flex;
      justify-content: center; align-items: center; gap: 7px; border: 1px solid var(--line);
      color: var(--ink); background: var(--panel); cursor: pointer;
    }
    .icon-button:hover { background: var(--soft); }
    .icon-button svg { width: 18px; height: 18px; fill: none; stroke: var(--ink); stroke-width: 1.7; }
    .language-menu {
      position: absolute; z-index: 4; top: calc(100% + 8px); right: 0; min-width: 164px;
      max-height: max(0px, calc(100vh - 88px)); max-height: max(0px, calc(100dvh - 88px)); overflow-y: auto; overscroll-behavior: contain;
      padding: 6px; display: flex; flex-direction: column; gap: 4px;
      border: 1px solid var(--line); border-radius: 8px; background: var(--panel);
    }
    .language-menu[hidden] { display: none; }
    .language-option {
      width: 100%; min-height: 38px; padding: 0 10px; display: flex; align-items: center;
      border: 0; border-radius: 8px; background: var(--panel); color: var(--ink); text-align: left; cursor: pointer;
    }
    .language-option:hover, .language-option[aria-pressed="true"] { background: var(--soft); }
    main { width: min(100% - 40px, 680px); margin: 70px auto 72px; }
    .drop-zone {
      min-height: 290px; padding: 42px 26px; display: flex; flex-direction: column;
      align-items: center; justify-content: center; text-align: center; cursor: pointer;
      border: 1px dashed var(--line); border-radius: 8px; background: var(--drop); color: var(--ink);
      outline: none;
    }
    .drop-zone:focus-visible { border-color: var(--accent); outline: 2px solid var(--accent); outline-offset: 3px; }
    .drop-zone.dragging { border-color: var(--accent); background: var(--soft); }
    .upload-mark {
      width: 54px; height: 54px; margin-bottom: 22px; display: grid; place-items: center;
      border-radius: 8px; color: var(--accent); background: var(--soft);
    }
    .upload-mark svg { width: 27px; height: 27px; fill: none; stroke: currentColor; stroke-width: 1.6; }
    h1 { margin: 0 0 8px; color: var(--ink); font-size: 20px; line-height: 1.4; font-weight: 600; }
    .drop-copy { margin: 0 0 22px; color: var(--muted); line-height: 1.6; }
    .select-button {
      min-height: 42px; padding: 0 22px; color: var(--button-ink); background: var(--button);
      border: 1px solid var(--button); cursor: pointer;
    }
    .select-button:hover { background: var(--button-hover); border-color: var(--button-hover); }
    .limits { margin: 18px 0 0; text-align: center; color: var(--muted); line-height: 1.75; }
    .limits p { margin: 0; }
    .lifetime-line { margin-bottom: 8px; }
    .lifetime-picker { min-height: 30px; display: flex; justify-content: center; align-items: center; flex-wrap: wrap; gap: 8px; }
    .lifetime-picker[hidden] { display: none; }
    .lifetime-input { width: 86px; height: 36px; padding: 0 9px; text-align: center; color: var(--ink); }
    .lifetime-options { display: flex; align-items: center; justify-content: center; flex-wrap: wrap; gap: 8px; }
    .download-count-line { margin: 8px 0; display: flex; justify-content: center; align-items: center; gap: 8px; }
    .download-count-line[hidden] { display: none; }
    .duration-chip { min-width: 54px; min-height: 36px; padding: 0 13px; border: 1px solid var(--line); background: var(--panel); color: var(--ink); cursor: pointer; }
    .duration-chip:hover, .duration-chip.selected { border-color: var(--accent); background: var(--soft); color: var(--ink); }
    .upload-states { width: min(100%, 420px); margin-top: 20px; display: grid; gap: 14px; text-align: left; color: var(--muted); }
    .upload-states[hidden] { display: none; }
    .upload-state { position: relative; width: 100%; min-width: 0; padding-right: 38px; color: var(--muted); }
    .upload-header { min-width: 0; display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; }
    .upload-file-name { min-width: 0; overflow-wrap: anywhere; }
    .upload-status { flex: 0 0 auto; text-align: right; }
    .upload-cancel { position: absolute; top: 50%; right: 0; transform: translateY(-50%); width: 28px; height: 28px; padding: 0; display: grid; place-items: center; border: 1px solid var(--line); border-radius: 8px; color: var(--muted); background: var(--panel); cursor: pointer; line-height: 1; font-size: 18px; }
    .upload-cancel:hover { color: var(--ink); border-color: var(--accent); }
    .progress-track { height: 8px; margin-top: 9px; overflow: hidden; border-radius: 8px; background: var(--soft); }
    .progress-value { width: 0; height: 100%; border-radius: 8px; background: var(--accent); transition: width .12s linear; }
    .records { margin-top: 28px; display: grid; gap: 10px; }
    .record {
      min-height: 76px; padding: 15px 18px; display: flex; flex-direction: column;
      justify-content: center; gap: 5px; border: 1px solid var(--line); border-radius: 8px;
      background: var(--record); cursor: pointer;
    }
    .record:hover { border-color: var(--accent); }
    .record-name, .record-link { min-width: 0; white-space: normal; overflow-wrap: anywhere; }
    .record-name { color: var(--ink); font-weight: 600; }
    .record-link, .record-expiry { color: var(--muted); font-size: 13px; }
    .feedback { width: min(100%, 420px); margin-top: 12px; color: var(--error); text-align: center; }
    .feedback[hidden] { display: none; }
    .server-error-main {
      min-height: calc(100vh - 76px); min-height: calc(100dvh - 76px);
      margin: 0 auto; display: grid; place-items: center;
    }
    .server-error-main .feedback { margin: 0; color: var(--ink); transform: translateY(-24px); }
    .toast {
      position: fixed; z-index: 5; left: 50%; bottom: 24px; padding: 11px 18px;
      border-radius: 8px; color: var(--toast-ink); background: var(--toast);
      opacity: 0; transform: translate(-50%, 10px); transition: opacity .3s ease, transform .3s ease;
      pointer-events: none;
    }
    .toast.visible { opacity: 1; transform: translate(-50%, 0); }
    @media (max-width: 520px) {
      .topbar { width: calc(100% - 32px); height: 64px; }
      main { width: calc(100% - 32px); margin-top: 48px; }
      .server-error-main { min-height: calc(100vh - 64px); min-height: calc(100dvh - 64px); margin-top: 0; }
      .drop-zone { min-height: 260px; padding: 32px 18px; }
    }
  </style>
<!--CUSTOM_CSS-->
</head>
<body>
  <header class="topbar">
            <div class="brand" id="brand"><b>FrostPeak</b> Relayer</div>
    <nav class="toolbar" aria-label="Display settings">
      <div class="language-control">
      <button class="icon-button" id="languageButton" type="button" aria-label="Switch language" aria-expanded="false" aria-haspopup="true">
        <svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"></circle><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"></path></svg>
      </button>
      <div class="language-menu" id="languageMenu" role="menu" hidden>
        <button class="language-option" type="button" data-language="en" role="menuitem">English</button>
        <button class="language-option" type="button" data-language="es" role="menuitem">Español</button>
        <button class="language-option" type="button" data-language="de" role="menuitem">Deutsch</button>
        <button class="language-option" type="button" data-language="fr" role="menuitem">Français</button>
        <button class="language-option" type="button" data-language="ru" role="menuitem">Русский</button>
        <button class="language-option" type="button" data-language="ko" role="menuitem">한국어</button>
        <button class="language-option" type="button" data-language="ja" role="menuitem">日本語</button>
        <button class="language-option" type="button" data-language="zh-CN" role="menuitem">简体中文</button>
        <button class="language-option" type="button" data-language="zh-TW" role="menuitem">繁體中文</button>
      </div>
      </div>
      <button class="icon-button" id="themeButton" type="button" aria-label="Theme"></button>
    </nav>
  </header>
  <main id="main">
    <section class="drop-zone" id="dropZone" tabindex="0" role="button">
      <div class="upload-mark" aria-hidden="true">
        <svg viewBox="0 0 24 24"><path d="M12 16V4m0 0L7.5 8.5M12 4l4.5 4.5M5 14v5h14v-5"></path></svg>
      </div>
      <h1 data-i18n="dropTitle">拖放文件到这里</h1>
      <p class="drop-copy" data-i18n="dropCopy">或点击浏览选择文件</p>
      <button class="select-button" id="selectButton" type="button" data-i18n="selectFile">选择文件</button>
      <input id="fileInput" type="file" multiple hidden>
      <div class="upload-states" id="uploadStates" hidden></div>
      <div class="feedback" id="feedback" role="alert" hidden></div>
    </section>
    <div class="limits" aria-live="polite">
      <div class="lifetime-line">
        <p id="lifetimeText"></p>
        <div class="lifetime-picker" id="lifetimePicker" hidden></div>
      </div>
      <div class="download-count-line" id="downloadCountLine" hidden></div>
      <p id="sizeText"></p>
    </div>
    <section class="records" id="records" aria-live="polite"></section>
  </main>
  <div class="toast" id="toast" role="status">已复制</div>
  <script>
  (() => {
    const text = {
      "zh-CN": {
        dropTitle: "拖放文件到这里", dropCopy: "或点击浏览选择文件", selectFile: "选择文件",
        lifetime: "文件可访问的时间为{duration}，", lifetimeLabel: "有效期：", customLifetimeLabel: "有效期：",
        hourUnit: "小时", withinLifetime: "（{duration}以内）", maxSize: "允许{size}以内的上传。",
        uploading: "正在上传", uploadingDone: "上传完成", cancelUpload: "取消上传", expiryTime: "到期时间：{date}",
        copied: "已复制", tooLarge: "过大的文件", uploadFailed: "上传失败，请稍后重试。",
        invalidLifetime: "请选择有效的文件有效期。",
        fileExpired: "此分享链接已过期或不存在。", fileUnavailable: "文件暂时无法下载。",
        languageLabel: "选择语言", chineseLanguage: "简体中文", themeSystem: "跟随系统",
        themeLight: "浅色模式", themeDark: "深色模式", chooseFile: "请选择一个文件",
        toolbarLabel: "显示设置", dayUnit: "天", oneFileRequired: "一次只能上传一个文件。",
        multipartRequired: "请选择要上传的文件。", notFound: "页面不存在。", downloadLimitReached: "当前链接达到并发下载限制，请稍后再试。"
      },
      "en": {
        dropTitle: "Drop a file here", dropCopy: "or browse to choose a file", selectFile: "Choose file",
        lifetime: "Files are available for {duration},", lifetimeLabel: "Lifetime:", customLifetimeLabel: "Lifetime:",
        hourUnit: "h", withinLifetime: "(up to {duration})", maxSize: "Allow uploads up to {size}.",
        uploading: "Uploading", uploadingDone: "Upload complete", cancelUpload: "Cancel upload", expiryTime: "Expires: {date}",
        copied: "Copied", tooLarge: "Oversized file", uploadFailed: "Upload failed. Please try again.",
        invalidLifetime: "Choose a valid file lifetime.",
        fileExpired: "This share link has expired or does not exist.", fileUnavailable: "The file is temporarily unavailable.",
        languageLabel: "Choose language", chineseLanguage: "Simplified Chinese", themeSystem: "System theme",
        themeLight: "Light theme", themeDark: "Dark theme", chooseFile: "Choose a file",
        toolbarLabel: "Display settings", dayUnit: "d", oneFileRequired: "Upload one file at a time.",
        multipartRequired: "Choose a file to upload.", notFound: "Page not found.", downloadLimitReached: "This link has reached its simultaneous download limit. Please try again later."
      },
      "es": {
        dropTitle: "Suelta un archivo aquí", dropCopy: "o búscalo para seleccionarlo", selectFile: "Elegir archivo",
        lifetime: "Los archivos están disponibles durante {duration},", lifetimeLabel: "Duración:", customLifetimeLabel: "Duración:",
        hourUnit: "h", dayUnit: "d", withinLifetime: "(hasta {duration})", maxSize: "Se permite subir archivos de hasta {size}.",
        uploading: "Subiendo", uploadingDone: "Subida completada", cancelUpload: "Cancelar carga", expiryTime: "Fecha de caducidad: {date}",
        copied: "Copiado", tooLarge: "Archivo demasiado grande", uploadFailed: "No se pudo subir el archivo. Inténtalo de nuevo.",
        invalidLifetime: "Elige un período de disponibilidad válido.", fileExpired: "Este enlace ha caducado o no existe.",
        fileUnavailable: "El archivo no está disponible para descargar en este momento.", languageLabel: "Elegir idioma",
        themeSystem: "Tema del sistema", themeLight: "Tema claro", themeDark: "Tema oscuro", chooseFile: "Elige un archivo",
        toolbarLabel: "Ajustes de pantalla", oneFileRequired: "Sube un archivo cada vez.", multipartRequired: "Elige un archivo para subir.", notFound: "La página no existe.", downloadLimitReached: "Este enlace ha alcanzado el límite de descargas simultáneas. Inténtalo de nuevo más tarde."
      },
      "de": {
        dropTitle: "Datei hier ablegen", dropCopy: "oder Datei im Browser auswählen", selectFile: "Datei auswählen",
        lifetime: "Dateien sind {duration} lang verfügbar,", lifetimeLabel: "Verfügbarkeit:", customLifetimeLabel: "Verfügbarkeit:",
        hourUnit: "h", dayUnit: "T", withinLifetime: "(bis zu {duration})", maxSize: "Dateien bis {size} können hochgeladen werden.",
        uploading: "Wird hochgeladen", uploadingDone: "Upload abgeschlossen", cancelUpload: "Upload abbrechen", expiryTime: "Läuft ab am: {date}",
        copied: "Kopiert", tooLarge: "Datei zu groß", uploadFailed: "Upload fehlgeschlagen. Bitte versuche es erneut.",
        invalidLifetime: "Wähle eine gültige Verfügbarkeitsdauer.", fileExpired: "Dieser Freigabelink ist abgelaufen oder existiert nicht.",
        fileUnavailable: "Die Datei kann derzeit nicht heruntergeladen werden.", languageLabel: "Sprache auswählen",
        themeSystem: "Systemdesign", themeLight: "Helles Design", themeDark: "Dunkles Design", chooseFile: "Wähle eine Datei",
        toolbarLabel: "Anzeigeeinstellungen", oneFileRequired: "Bitte jeweils nur eine Datei hochladen.", multipartRequired: "Wähle eine Datei zum Hochladen.", notFound: "Die Seite wurde nicht gefunden.", downloadLimitReached: "Für diesen Link ist die maximale Zahl gleichzeitiger Downloads erreicht. Bitte versuche es später erneut."
      },
      "fr": {
        dropTitle: "Déposez un fichier ici", dropCopy: "ou parcourez vos fichiers pour en choisir un", selectFile: "Choisir un fichier",
        lifetime: "Les fichiers sont disponibles pendant {duration},", lifetimeLabel: "Durée :", customLifetimeLabel: "Durée :",
        hourUnit: "h", dayUnit: "j", withinLifetime: "(jusqu’à {duration})", maxSize: "L’envoi de fichiers jusqu’à {size} est autorisé.",
        uploading: "Envoi en cours", uploadingDone: "Envoi terminé", cancelUpload: "Annuler l’envoi", expiryTime: "Expiration : {date}",
        copied: "Copié", tooLarge: "Fichier trop volumineux", uploadFailed: "Échec de l’envoi. Veuillez réessayer.",
        invalidLifetime: "Choisissez une durée de disponibilité valide.", fileExpired: "Ce lien de partage a expiré ou n’existe pas.",
        fileUnavailable: "Le fichier ne peut pas être téléchargé pour le moment.", languageLabel: "Choisir la langue",
        themeSystem: "Thème du système", themeLight: "Thème clair", themeDark: "Thème sombre", chooseFile: "Choisissez un fichier",
        toolbarLabel: "Paramètres d’affichage", oneFileRequired: "Veuillez envoyer un seul fichier à la fois.", multipartRequired: "Choisissez un fichier à envoyer.", notFound: "Page introuvable.", downloadLimitReached: "Le nombre maximal de téléchargements simultanés pour ce lien est atteint. Réessayez plus tard."
      },
      "ru": {
        dropTitle: "Перетащите файл сюда", dropCopy: "или выберите файл через обзор", selectFile: "Выбрать файл",
        lifetime: "Файл будет доступен в течение {duration},", lifetimeLabel: "Срок действия:", customLifetimeLabel: "Срок действия:",
        hourUnit: "ч", dayUnit: "дн.", withinLifetime: "(не более {duration})", maxSize: "Можно загружать файлы размером до {size}.",
        uploading: "Загрузка", uploadingDone: "Загрузка завершена", cancelUpload: "Отменить загрузку", expiryTime: "Истекает: {date}",
        copied: "Скопировано", tooLarge: "Файл слишком большой", uploadFailed: "Не удалось загрузить файл. Повторите попытку позже.",
        invalidLifetime: "Выберите допустимый срок действия файла.", fileExpired: "Срок действия ссылки истёк или ссылка не существует.",
        fileUnavailable: "Сейчас файл недоступен для скачивания.", languageLabel: "Выбрать язык",
        themeSystem: "Системная тема", themeLight: "Светлая тема", themeDark: "Тёмная тема", chooseFile: "Выберите файл",
        toolbarLabel: "Настройки отображения", oneFileRequired: "За один раз можно загрузить только один файл.",
        multipartRequired: "Выберите файл для загрузки.", notFound: "Страница не найдена.", downloadLimitReached: "Для этой ссылки достигнут предел одновременных загрузок. Повторите попытку позже."
      },
      "ko": {
        dropTitle: "파일을 여기에 놓으세요", dropCopy: "또는 찾아보기에서 파일을 선택하세요", selectFile: "파일 선택",
        lifetime: "파일은 {duration} 동안 이용할 수 있습니다,", lifetimeLabel: "유효 기간:", customLifetimeLabel: "유효 기간:",
        hourUnit: "시간", dayUnit: "일", withinLifetime: "({duration} 이내)", maxSize: "{size} 이하의 파일 업로드를 허용합니다.",
        uploading: "업로드 중", uploadingDone: "업로드 완료", cancelUpload: "업로드 취소", expiryTime: "만료 시간: {date}",
        copied: "복사됨", tooLarge: "파일이 너무 큽니다", uploadFailed: "업로드하지 못했습니다. 잠시 후 다시 시도하세요.",
        invalidLifetime: "올바른 파일 유효 기간을 선택하세요.", fileExpired: "공유 링크가 만료되었거나 존재하지 않습니다.",
        fileUnavailable: "현재 파일을 다운로드할 수 없습니다.", languageLabel: "언어 선택",
        themeSystem: "시스템 테마", themeLight: "라이트 테마", themeDark: "다크 테마", chooseFile: "파일을 선택하세요",
        toolbarLabel: "화면 설정", oneFileRequired: "한 번에 파일 하나만 업로드할 수 있습니다.", multipartRequired: "업로드할 파일을 선택하세요.", notFound: "페이지를 찾을 수 없습니다.", downloadLimitReached: "이 링크의 동시 다운로드 한도에 도달했습니다. 잠시 후 다시 시도하세요."
      },
      "ja": {
        dropTitle: "ファイルをここにドロップ", dropCopy: "または参照してファイルを選択", selectFile: "ファイルを選択",
        lifetime: "ファイルを{duration}間利用できます,", lifetimeLabel: "有効期間:", customLifetimeLabel: "有効期間:",
        hourUnit: "時間", dayUnit: "日", withinLifetime: "（{duration}以内）", maxSize: "{size}以下のファイルをアップロードできます。",
        uploading: "アップロード中", uploadingDone: "アップロード完了", cancelUpload: "アップロードをキャンセル", expiryTime: "有効期限: {date}",
        copied: "コピーしました", tooLarge: "ファイルが大きすぎます", uploadFailed: "アップロードに失敗しました。もう一度お試しください。",
        invalidLifetime: "有効なファイル有効期間を選択してください。", fileExpired: "この共有リンクは期限切れか、存在しません。",
        fileUnavailable: "現在ファイルをダウンロードできません。", languageLabel: "言語を選択",
        themeSystem: "システム設定", themeLight: "ライトモード", themeDark: "ダークモード", chooseFile: "ファイルを選択してください",
        toolbarLabel: "表示設定", oneFileRequired: "一度にアップロードできるファイルは1つです。", multipartRequired: "アップロードするファイルを選択してください。", notFound: "ページが見つかりません。", downloadLimitReached: "このリンクの同時ダウンロード数が上限に達しました。しばらくしてから再試行してください。"
      },
      "zh-TW": {
        dropTitle: "拖放檔案到這裡", dropCopy: "或點擊瀏覽選擇檔案", selectFile: "選擇檔案",
        lifetime: "檔案可存取時間為{duration}，", lifetimeLabel: "有效期：", customLifetimeLabel: "有效期：",
        hourUnit: "小時", dayUnit: "天", withinLifetime: "（{duration}以內）", maxSize: "允許上傳不超過{size}的檔案。",
        uploading: "正在上傳", uploadingDone: "上傳完成", cancelUpload: "取消上傳", expiryTime: "到期時間：{date}",
        copied: "已複製", tooLarge: "檔案過大", uploadFailed: "上傳失敗，請稍後再試。",
        invalidLifetime: "請選擇有效的檔案有效期。", fileExpired: "此分享連結已過期或不存在。",
        fileUnavailable: "檔案暫時無法下載。", languageLabel: "選擇語言",
        themeSystem: "跟隨系統", themeLight: "淺色模式", themeDark: "深色模式", chooseFile: "請選擇一個檔案",
        toolbarLabel: "顯示設定", oneFileRequired: "一次只能上傳一個檔案。", multipartRequired: "請選擇要上傳的檔案。", notFound: "頁面不存在。", downloadLimitReached: "目前連結已達並發下載限制，請稍後再試。"
      }
    };
    const languageNames = { en: "English", es: "Español", de: "Deutsch", fr: "Français", ru: "Русский", ko: "한국어", ja: "日本語", "zh-CN": "简体中文", "zh-TW": "繁體中文" };
    const countText = {
      en: { label: "Downloads allowed:", unit: "times", unlimited: "Unlimited", invalid: "Enter a positive whole number.", exhausted: "The download limit for this link has been reached. No more downloads are available.", missing: "File not found. Possible reasons: the link is incorrect or has expired......", sizeSuffix: ", cannot be changed after upload." },
      es: { label: "Descargas permitidas:", unit: "veces", unlimited: "Ilimitadas", invalid: "Introduce un número entero positivo.", exhausted: "Se ha agotado el número de descargas de este enlace. No se puede descargar más.", missing: "No se encontró el archivo. Puede que el enlace sea incorrecto o haya caducado......", sizeSuffix: ", no se puede cambiar después de subir." },
      de: { label: "Downloads erlaubt:", unit: "Mal", unlimited: "Unbegrenzt", invalid: "Gib eine positive ganze Zahl ein.", exhausted: "Das Downloadlimit für diesen Link ist erreicht. Weitere Downloads sind nicht möglich.", missing: "Datei nicht gefunden. Mögliche Gründe: Der Link ist falsch oder abgelaufen......", sizeSuffix: ", nach dem Upload nicht mehr änderbar." },
      fr: { label: "Téléchargements autorisés :", unit: "fois", unlimited: "Illimité", invalid: "Saisissez un nombre entier positif.", exhausted: "Le nombre de téléchargements autorisés pour ce lien est épuisé.", missing: "Fichier introuvable. Causes possibles : le lien est incorrect ou a expiré......", sizeSuffix: ", non modifiable après l’envoi." },
      ru: { label: "Разрешено скачиваний:", unit: "раз", unlimited: "Без ограничений", invalid: "Введите положительное целое число.", exhausted: "Лимит скачиваний по этой ссылке исчерпан. Новые скачивания недоступны.", missing: "Файл не найден. Возможные причины: ссылка неверна или срок её действия истёк......", sizeSuffix: ", после загрузки изменить нельзя." },
      ko: { label: "허용 다운로드 횟수:", unit: "회", unlimited: "무제한", invalid: "양의 정수를 입력하세요.", exhausted: "이 링크의 다운로드 횟수를 모두 사용했습니다. 더 이상 다운로드할 수 없습니다.", missing: "파일을 찾을 수 없습니다. 링크가 잘못되었거나 만료되었을 수 있습니다......", sizeSuffix: ", 업로드 후 변경할 수 없습니다." },
      ja: { label: "ダウンロード可能数：", unit: "回", unlimited: "無制限", invalid: "1以上の整数を入力してください。", exhausted: "このリンクのダウンロード回数は上限に達しました。これ以上ダウンロードできません。", missing: "ファイルが見つかりません。リンクが正しくないか、期限切れの可能性があります......", sizeSuffix: "。アップロード後は変更できません" },
      "zh-CN": { label: "可下载：", unit: "次", unlimited: "无限", invalid: "请输入正整数。", exhausted: "当前链接下载次数已用完，不可下载。", missing: "未找到该文件。可能是：链接有误、链接已过期......", sizeSuffix: "，上传后不可更改" },
      "zh-TW": { label: "可下載：", unit: "次", unlimited: "無限", invalid: "請輸入正整數。", exhausted: "目前連結下載次數已用完，不可下載。", missing: "未找到該檔案。可能是：連結有誤、連結已過期......", sizeSuffix: "，上傳後不可更改" }
    };
    const storageGet = key => { try { return localStorage.getItem(key); } catch { return null; } };
    const storageSet = (key, value) => { try { localStorage.setItem(key, value); } catch {} };
    const storedLanguage = storageGet("frostpeak-language");
    const supportedLanguages = Object.keys(text);
    function matchLanguage(tag) {
      const normalized = String(tag || "").toLowerCase();
      if (normalized.startsWith("zh")) return /hant|tw|hk|mo/.test(normalized) ? "zh-TW" : "zh-CN";
      const base = normalized.split(/[-_]/)[0];
      return supportedLanguages.find(item => item.toLowerCase() === base) || null;
    }
    const browserLanguages = navigator.languages && navigator.languages.length ? navigator.languages : [navigator.language || ""];
    let language = supportedLanguages.includes(storedLanguage) ? storedLanguage
      : browserLanguages.map(matchLanguage).find(Boolean) || "en";
    const themeModes = ["system", "light", "dark"];
    let theme = themeModes.includes(storageGet("frostpeak-theme")) ? storageGet("frostpeak-theme") : "system";
    let brandTitle = "FrostPeak Relayer";
    let customDownloadCountValue = "";
    const $ = id => document.getElementById(id);
    function attachDigitsOnlyInput(input, onValueChanged) {
      let acceptedValue = input.value;
      input.addEventListener("input", () => {
        if (/^[0-9]*$/.test(input.value)) acceptedValue = input.value;
        else input.value = acceptedValue;
        onValueChanged(input.value);
      });
    }
    const translate = (key, args = {}) => Object.entries(args).reduce(
      (result, pair) => result.replace("{" + pair[0] + "}", pair[1]), text[language][key] || key);
    const icons = {
      system: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="4" width="18" height="13" rx="2"></rect><path d="M8 21h8m-4-4v4"></path></svg>',
      light: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="4"></circle><path d="M12 2v2m0 16v2M4.93 4.93l1.42 1.42m11.3 11.3 1.42 1.42M2 12h2m16 0h2M4.93 19.07l1.42-1.42m11.3-11.3 1.42-1.42"></path></svg>',
      dark: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M20.2 15.1A8.6 8.6 0 0 1 8.9 3.8 8.7 8.7 0 1 0 20.2 15.1Z"></path></svg>'
    };
    function applyLanguage() {
      document.documentElement.lang = language;
      document.querySelectorAll("[data-i18n]").forEach(node => node.textContent = text[language][node.dataset.i18n]);
      document.querySelector(".toolbar").setAttribute("aria-label", text[language].toolbarLabel);
      $("languageButton").title = text[language].languageLabel;
      $("languageButton").setAttribute("aria-label", text[language].languageLabel);
      document.querySelectorAll(".language-option").forEach(option => {
        option.textContent = languageNames[option.dataset.language];
        option.setAttribute("aria-pressed", option.dataset.language === language ? "true" : "false");
      });
      $("toast").textContent = text[language].copied;
      document.title = brandTitle;
      document.querySelectorAll(".upload-status").forEach(status => {
        status.textContent = status.dataset.state === "complete" ? text[language].uploadingDone
        : status.dataset.state === "failed" ? translate(status.dataset.messageKey || "uploadFailed")
          : text[language].uploading;
      });
      document.querySelectorAll(".upload-cancel").forEach(button => {
        button.setAttribute("aria-label", text[language].cancelUpload);
        button.title = text[language].cancelUpload;
      });
      if (!$("feedback").hidden && feedbackKey) $("feedback").textContent = text[language][feedbackKey];
      if (policy) renderPolicy();
      renderRecords();
      if (document.body.dataset.serverVerify) showServerError(document.body.dataset.serverVerify);
    }
    function renderBrand(markup) {
      const brand = $("brand");
      brand.replaceChildren();
      const source = String(markup || "<b>FrostPeak</b> Relayer");
      brandTitle = source.replace(/<\/?b>/gi, "");
      document.title = brandTitle;
      const stack = [brand];
      const parts = source.split(/(<\/?b>)/gi);
      for (const part of parts) {
        if (/^<b>$/i.test(part)) {
          const bold = document.createElement("b");
          stack[stack.length - 1].append(bold);
          stack.push(bold);
        } else if (/^<\/b>$/i.test(part)) {
          if (stack.length > 1) stack.pop();
        } else if (part) {
          stack[stack.length - 1].append(document.createTextNode(part));
        }
      }
    }
    function applyTheme() {
      document.documentElement.dataset.theme = theme;
      $("themeButton").innerHTML = icons[theme];
      const label = theme === "system" ? text[language].themeSystem
        : theme === "light" ? text[language].themeLight : text[language].themeDark;
      $("themeButton").title = label;
      $("themeButton").setAttribute("aria-label", label);
    }
    const languageMenu = $("languageMenu");
    $("languageButton").addEventListener("click", event => {
      event.stopPropagation();
      languageMenu.hidden = !languageMenu.hidden;
      $("languageButton").setAttribute("aria-expanded", String(!languageMenu.hidden));
    });
    document.querySelectorAll(".language-option").forEach(option => option.addEventListener("click", () => {
      language = option.dataset.language;
      storageSet("frostpeak-language", language);
      languageMenu.hidden = true;
      $("languageButton").setAttribute("aria-expanded", "false");
      applyLanguage();
      applyTheme();
      renderRecords();
    }));
    document.addEventListener("click", event => {
      if (!event.target.closest(".language-control")) {
        languageMenu.hidden = true;
        $("languageButton").setAttribute("aria-expanded", "false");
      }
    });
    document.addEventListener("keydown", event => {
      if (event.key === "Escape") {
        languageMenu.hidden = true;
        $("languageButton").setAttribute("aria-expanded", "false");
      }
    });
    $("themeButton").addEventListener("click", () => {
      theme = themeModes[(themeModes.indexOf(theme) + 1) % themeModes.length];
      storageSet("frostpeak-theme", theme);
      applyTheme();
    });

    const historyKey = "frostpeak-relayer-history-v1";
    let policy = null;
    let fileConcurrencyController = null;
    let chunkConcurrencyController = null;
    let records = [];
    let selectedLifetimeHours = null;
    let customLifetimeValue = "";
    let toastTimer = 0;
    let feedbackTimer = 0;
    let feedbackKey = null;
    function saveRecords() {
      try { localStorage.setItem(historyKey, JSON.stringify(records)); } catch {}
    }
    function readRecords() {
      try {
        const parsed = JSON.parse(localStorage.getItem(historyKey) || "[]");
        return Array.isArray(parsed) ? parsed : [];
      } catch { return []; }
    }
    function formatExpiry(timestamp) {
      const date = new Date(Number(timestamp));
      if (!Number.isFinite(date.getTime())) return "mm/dd/yyyy";
      try {
        const locales = navigator.languages && navigator.languages.length
          ? navigator.languages : navigator.language ? [navigator.language] : undefined;
        return new Intl.DateTimeFormat(locales, {
          year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit"
        }).format(date);
      } catch {
        return "mm/dd/yyyy";
      }
    }
    function renderRecords() {
      records = records.filter(record => Number(record.expiresAt) > Date.now());
      saveRecords();
      const root = $("records");
      root.replaceChildren();
      records.forEach(record => {
        const card = document.createElement("article");
        card.className = "record";
        card.tabIndex = 0;
        card.setAttribute("role", "button");
        card.setAttribute("aria-label", record.fileName + " " + record.url);
        const name = document.createElement("div");
        name.className = "record-name";
        name.textContent = record.fileName;
        const url = document.createElement("div");
        url.className = "record-link";
        url.textContent = record.url;
        const expiry = document.createElement("div");
        expiry.className = "record-expiry";
        expiry.textContent = translate("expiryTime", { date: formatExpiry(record.expiresAt) });
        card.append(name, url, expiry);
        card.addEventListener("click", () => copyLink(record.url));
        card.addEventListener("keydown", event => {
          if (event.key === "Enter" || event.key === " ") { event.preventDefault(); copyLink(record.url); }
        });
        root.append(card);
      });
    }
    function showToast() {
      clearTimeout(toastTimer);
      $("toast").textContent = text[language].copied;
      $("toast").classList.add("visible");
      toastTimer = setTimeout(() => {
        $("toast").classList.remove("visible");
      }, 2700);
    }
    async function copyLink(value) {
      try {
        if (navigator.clipboard && window.isSecureContext) await navigator.clipboard.writeText(value);
        else {
          const field = document.createElement("textarea");
          field.value = value;
          field.style.position = "fixed";
          field.style.opacity = "0";
          document.body.append(field);
          field.select();
          document.execCommand("copy");
          field.remove();
        }
        showToast();
      } catch { showFeedback("uploadFailed"); }
    }
    function showFeedback(key) {
      clearTimeout(feedbackTimer);
      feedbackKey = key;
      $("feedback").textContent = key === "invalidDownloadCount" ? countText[language].invalid
        : text[language][key] || text[language].uploadFailed;
      $("feedback").hidden = false;
      feedbackTimer = setTimeout(clearFeedback, 3000);
    }
    function clearFeedback() {
      clearTimeout(feedbackTimer);
      feedbackTimer = 0;
      feedbackKey = null;
      $("feedback").hidden = true;
      $("feedback").textContent = "";
    }
    function formatSize(bytes) {
      const units = ["B", "KB", "MB", "GB", "TB"];
      let size = bytes, index = 0;
      while (size >= 1024 && index < units.length - 1) { size /= 1024; index++; }
      const rounded = index === 0 ? Math.round(size) : Math.round(size * 10) / 10;
      return rounded + units[index];
    }
    function formatDuration(hours) {
      if (hours % 24 === 0) {
        const days = hours / 24;
        return days + text[language].dayUnit;
      }
      return hours + text[language].hourUnit;
    }
    function renderPolicy() {
      const lifetimeText = $("lifetimeText");
      const picker = $("lifetimePicker");
      picker.replaceChildren();
      picker.classList.remove("lifetime-options");
      if (policy.allowCustomLifetime) {
        lifetimeText.hidden = true;
        picker.hidden = false;
        const label = document.createElement("span");
        label.textContent = translate("customLifetimeLabel");
        const input = document.createElement("input");
        input.className = "lifetime-input";
        input.id = "customLifetimeHours";
        input.type = "text";
        input.inputMode = "numeric";
        input.placeholder = String(policy.lifetimeHours);
        input.value = customLifetimeValue;
        attachDigitsOnlyInput(input, value => { customLifetimeValue = value; });
        const unit = document.createElement("span");
        unit.textContent = text[language].hourUnit;
        const within = document.createElement("span");
        within.textContent = translate("withinLifetime", { duration: formatDuration(policy.lifetimeHours) });
        picker.append(label, input, unit, within);
      } else {
        const options = policy.lifetimeOptionsHours || [];
        if (options.length > 1) {
          lifetimeText.hidden = true;
          picker.hidden = false;
          picker.classList.add("lifetime-options");
          const label = document.createElement("span");
          label.textContent = translate("lifetimeLabel");
          picker.append(label);
          if (!options.includes(selectedLifetimeHours)) selectedLifetimeHours = policy.lifetimeHours;
          options.forEach(hours => {
            const chip = document.createElement("button");
            chip.type = "button";
            chip.className = "duration-chip" + (hours === selectedLifetimeHours ? " selected" : "");
            chip.textContent = formatDuration(hours);
            chip.setAttribute("aria-pressed", String(hours === selectedLifetimeHours));
            chip.addEventListener("click", () => {
              selectedLifetimeHours = hours;
              renderPolicy();
            });
            picker.append(chip);
          });
        } else {
          picker.hidden = true;
          lifetimeText.hidden = false;
          lifetimeText.textContent = translate("lifetime", { duration: formatDuration(policy.lifetimeHours) });
        }
      }
      const countLine = $("downloadCountLine");
      countLine.replaceChildren();
      countLine.hidden = !policy.allowCustomDownloadCount;
      if (policy.allowCustomDownloadCount) {
        const label = document.createElement("span");
        label.textContent = countText[language].label;
        const input = document.createElement("input");
        input.className = "lifetime-input";
        input.id = "customDownloadCount";
        input.type = "text";
        input.inputMode = "numeric";
        input.placeholder = countText[language].unlimited;
        input.value = customDownloadCountValue;
        attachDigitsOnlyInput(input, value => { customDownloadCountValue = value; });
        const unit = document.createElement("span");
        unit.textContent = countText[language].unit;
        countLine.append(label, input, unit);
      }
      const sizeDescription = translate("maxSize", { size: formatSize(policy.maxFileBytes) }).replace(/[.!?。]+$/, "");
      $("sizeText").textContent = sizeDescription + countText[language].sizeSuffix;
    }
    async function loadPolicy() {
      try {
        const response = await fetch("/api/upload-policy", { cache: "no-store" });
        if (!response.ok) throw new Error();
        policy = await response.json();
        fileConcurrencyController = createFileConcurrencyController(Number.isInteger(Number(policy.maxConcurrentUploads))
          ? Number(policy.maxConcurrentUploads) : 2);
        renderBrand(policy.brandName);
        if (document.body.dataset.serverVerify) return;
        if (selectedLifetimeHours === null) selectedLifetimeHours = policy.lifetimeHours;
        renderPolicy();
      } catch {
        if (!document.body.dataset.serverVerify) showFeedback("uploadFailed");
      }
    }
    function showServerError(code) {
      const main = $("main");
      main.className = "server-error-main";
      main.replaceChildren();
      const message = document.createElement("div");
      message.className = "feedback";
      message.setAttribute("role", "alert");
      message.textContent = code === "countExhausted" ? countText[language].exhausted
        : code === "expired" ? text[language].fileExpired
        : code === "notFound" ? text[language].notFound
        : code === "missingFile" ? countText[language].missing
        : code === "busy" ? text[language].downloadLimitReached : text[language].fileUnavailable;
      main.append(message);
    }
    function sendUploadRequest(method, url, body, headers = {}, onProgress = null, sessionMonitor = null, cancelToken = null) {
      return new Promise((resolve, reject) => {
        const request = new XMLHttpRequest();
        request.open(method, url);
        request.timeout = 0;
        for (const [name, value] of Object.entries(headers)) request.setRequestHeader(name, value);
        let monitorStopped = false;
        let monitorTimer = null;
        let idleTimer = null;
        const resetIdleTimer = () => {
          if (sessionMonitor) return;
          clearTimeout(idleTimer);
          idleTimer = setTimeout(() => request.abort(), 30000);
        };
        const stopMonitor = () => {
          monitorStopped = true;
          clearTimeout(monitorTimer);
          clearTimeout(idleTimer);
        };
        const removeRequest = () => cancelToken?.requests.delete(request);
        if (cancelToken) {
          if (cancelToken.cancelled) { reject({ canceled: true }); return; }
          cancelToken.requests.add(request);
        }
        const probeSession = async () => {
          if (monitorStopped || !sessionMonitor) return;
          const controller = new AbortController();
          const probeTimeout = setTimeout(() => controller.abort(), 5000);
          try {
            const response = await fetch(`/api/uploads/${sessionMonitor.uploadId}/status`, {
              cache: "no-store", headers: { "X-Upload-Token": sessionMonitor.uploadToken },
              signal: controller.signal
            });
            if (response.status === 404) { request.abort(); return; }
            if (response.ok) {
              const status = await response.json();
              if (status.idleForMs >= 30000 && !status.finalizing) { request.abort(); return; }
            }
          } catch {} finally { clearTimeout(probeTimeout); }
          if (!monitorStopped) monitorTimer = setTimeout(probeSession, 1000);
        };
        request.upload.onprogress = event => {
          if (onProgress) onProgress(event.loaded, event.total, event.lengthComputable);
          resetIdleTimer();
        };
        request.onprogress = resetIdleTimer;
        request.onload = () => { stopMonitor(); removeRequest(); resolve({ status: request.status, text: request.responseText }); };
        request.onerror = () => { stopMonitor(); removeRequest(); reject(cancelToken?.cancelled ? { canceled: true } : { status: 0, text: "" }); };
        request.ontimeout = () => { stopMonitor(); removeRequest(); reject({ status: 0, text: "" }); };
        request.onabort = () => { stopMonitor(); removeRequest(); reject(cancelToken?.cancelled ? { canceled: true } : { status: 0, text: "" }); };
        if (sessionMonitor) monitorTimer = setTimeout(probeSession, 1000);
        else resetIdleTimer();
        request.send(body);
      });
    }
    async function sendUploadWithRetry(method, url, body, headers = {}, onProgress = null, sessionMonitor = null, cancelToken = null) {
      let lastError;
      for (let attempt = 0; attempt <= 5; attempt++) {
        if (cancelToken?.cancelled) throw { canceled: true };
        try {
          const response = await sendUploadRequest(method, url, body, headers, onProgress, sessionMonitor, cancelToken);
          if (response.status >= 200 && response.status < 300) return response;
          const retryable = response.status === 408 || response.status === 429 || response.status >= 500;
          if (!retryable || attempt === 5) throw response;
          lastError = response;
        } catch (error) {
          lastError = error;
          if (cancelToken?.cancelled || error?.canceled) throw { canceled: true };
          const status = Number(error && error.status) || 0;
          if ((status !== 0 && status !== 408 && status !== 429 && status < 500) || attempt === 5) throw error;
        }
        await new Promise(resolve => {
          const timer = setTimeout(() => { cancelToken?.waiters.delete(cancel); resolve(); }, Math.min(300 * (2 ** attempt), 3000));
          const cancel = () => { clearTimeout(timer); cancelToken.waiters.delete(cancel); resolve(); };
          if (cancelToken) {
            if (cancelToken.cancelled) cancel();
            else cancelToken.waiters.add(cancel);
          }
        });
      }
      throw lastError || { status: 0, text: "" };
    }
    function createFileConcurrencyController(maximum) {
      const maxLimit = Math.max(1, Math.min(10, Number(maximum) || 2));
      const controller = {
        maxLimit,
        limit: maxLimit > 2 ? 2 : maxLimit,
        phase: maxLimit > 2 ? "idle" : "fixed",
        windowStart: 0, windowBytes: 0, timer: null,
        active: 0, queue: []
      };
      const resetIdle = () => {
        clearTimeout(controller.timer);
        controller.timer = null;
        controller.limit = maxLimit > 2 ? 2 : maxLimit;
        controller.phase = maxLimit > 2 ? "idle" : "fixed";
        controller.windowBytes = 0;
      };
      const beginMeasurement = () => {
        if (controller.phase !== "idle") return;
        controller.phase = "measuring";
        controller.windowStart = performance.now();
        controller.windowBytes = 0;
        controller.timer = setTimeout(checkSpeed, 5000);
      };
      const checkSpeed = () => {
        if (controller.phase !== "measuring") return;
        if (controller.active === 0 && controller.queue.length === 0) { resetIdle(); return; }
        const elapsedSeconds = (performance.now() - controller.windowStart) / 1000;
        const averageMbps = controller.windowBytes * 8 / elapsedSeconds / 1_000_000;
        if (averageMbps >= 40) {
          controller.limit = controller.maxLimit;
          controller.phase = "unlocked";
          controller.timer = null;
          pump();
          return;
        }
        controller.windowStart = performance.now();
        controller.windowBytes = 0;
        controller.timer = setTimeout(checkSpeed, 5000);
      };
      const pump = () => {
        while (controller.active < controller.limit && controller.queue.length) {
          const item = controller.queue.shift();
          if (item.cancelToken?.cancelled) { item.reject({ canceled: true }); continue; }
          beginMeasurement();
          controller.active++;
          Promise.resolve().then(item.task).then(item.resolve, item.reject).finally(() => {
            controller.active--;
            if (controller.active === 0 && controller.queue.length === 0) resetIdle();
            pump();
          });
        }
      };
      controller.run = (task, cancelToken = null) => new Promise((resolve, reject) => {
        if (cancelToken?.cancelled) { reject({ canceled: true }); return; }
        controller.queue.push({ task, resolve, reject, cancelToken });
        pump();
      });
      controller.cancel = cancelToken => {
        const pending = controller.queue.filter(item => item.cancelToken === cancelToken);
        controller.queue = controller.queue.filter(item => item.cancelToken !== cancelToken);
        for (const item of pending) item.reject({ canceled: true });
      };
      controller.recordBytes = bytes => {
        if (controller.phase === "measuring" && bytes > 0) controller.windowBytes += bytes;
      };
      controller.dispose = () => clearTimeout(controller.timer);
      return controller;
    }
    function createChunkConcurrencyController(onBytes) {
      const controller = { limit: 2, phase: "measuring", active: new Set(), queues: new Map(), queueOrder: [],
        completedInWindow: 0, windowStartedAt: 0, timer: null, started: false };
      const startWindow = () => {
        if (controller.started) return;
        controller.started = true;
        controller.windowStartedAt = performance.now();
        controller.timer = setTimeout(checkWindow, 5000);
      };
      const resetWindow = () => {
        controller.phase = "measuring";
        controller.limit = 2;
        controller.completedInWindow = 0;
        controller.windowStartedAt = performance.now();
        clearTimeout(controller.timer);
        controller.timer = setTimeout(checkWindow, 5000);
        pump();
      };
      const checkWindow = () => {
        if (controller.phase !== "measuring") return;
        const pendingWindowChunks = [...controller.active].some(item => item.startedAt >= controller.windowStartedAt);
        if (pendingWindowChunks) {
          controller.timer = setTimeout(checkWindow, 50);
          return;
        }
        if (controller.completedInWindow > 0) {
          controller.phase = "expanded";
          controller.limit = 4;
          clearTimeout(controller.timer);
          controller.timer = null;
          for (const item of controller.active) {
            clearTimeout(item.timer);
            const remaining = Math.max(0, 4000 - (performance.now() - item.startedAt));
            item.timer = setTimeout(() => {
              if (controller.active.has(item)) resetWindow();
            }, remaining);
          }
          pump();
          return;
        }
        resetWindow();
      };
      const takeNext = () => {
        while (controller.queueOrder.length) {
          const token = controller.queueOrder.shift();
          const queue = controller.queues.get(token);
          if (!queue?.length) { controller.queues.delete(token); continue; }
          const item = queue.shift();
          if (queue.length) controller.queueOrder.push(token);
          else controller.queues.delete(token);
          return item;
        }
        return null;
      };
      const pump = () => {
        if (controller.queues.size) startWindow();
        while (controller.active.size < controller.limit && controller.queueOrder.length) {
          const item = takeNext();
          if (!item) break;
          if (item.cancelToken?.cancelled) { item.reject({ canceled: true }); continue; }
          item.startedAt = performance.now();
          controller.active.add(item);
          const timeoutMs = controller.phase === "expanded" ? 4000 : 2000;
          item.timer = setTimeout(() => {
            if (!controller.active.has(item)) return;
            resetWindow();
          }, timeoutMs);
          Promise.resolve().then(item.task).then(item.resolve, item.reject).finally(() => {
            clearTimeout(item.timer);
            controller.active.delete(item);
            const elapsed = performance.now() - item.startedAt;
            if (controller.phase === "measuring") {
              if (elapsed <= 2000 && item.startedAt >= controller.windowStartedAt) controller.completedInWindow++;
              else resetWindow();
            }
            pump();
            if (controller.active.size === 0 && controller.queueOrder.length === 0) {
              clearTimeout(controller.timer);
              controller.timer = null;
              controller.started = false;
              controller.phase = "measuring";
              controller.limit = 2;
              controller.completedInWindow = 0;
            }
          });
        }
      };
      controller.run = (task, cancelToken = null) => new Promise((resolve, reject) => {
        if (cancelToken?.cancelled) { reject({ canceled: true }); return; }
        startWindow();
        const item = { task, resolve, reject, cancelToken, timer: null, startedAt: 0 };
        let queue = controller.queues.get(cancelToken);
        if (!queue) {
          queue = [];
          controller.queues.set(cancelToken, queue);
          controller.queueOrder.push(cancelToken);
        }
        queue.push(item);
        pump();
      });
      controller.cancel = cancelToken => {
        const pending = controller.queues.get(cancelToken) || [];
        controller.queues.delete(cancelToken);
        controller.queueOrder = controller.queueOrder.filter(token => token !== cancelToken);
        for (const item of pending) item.reject({ canceled: true });
      };
      controller.recordBytes = bytes => onBytes(bytes);
      controller.dispose = () => {
        clearTimeout(controller.timer);
        for (const item of controller.active) clearTimeout(item.timer);
      };
      return controller;
    }
    async function uploadChunks(file, session, controller, progress, cancelToken) {
      if (session.chunkCount === 0) return;
      const received = Array(session.chunkCount).fill(0);
      let failed = null;
      const jobs = Array.from({ length: session.chunkCount }, (_, index) => controller.run(async () => {
        if (cancelToken.cancelled) throw { canceled: true };
        if (failed) throw { canceledByPeer: true };
        const start = index * session.chunkSize;
        const chunk = file.slice(start, Math.min(file.size, start + session.chunkSize));
        try {
          await sendUploadWithRetry("POST", `/api/uploads/${session.uploadId}/chunks/${index}`, chunk,
            { "Content-Type": "application/octet-stream", "X-Upload-Token": session.uploadToken },
            (loaded, total, computable) => {
              if (!computable) return;
              const next = Math.max(received[index], Math.min(loaded, chunk.size));
              const delta = next - received[index];
              received[index] = next;
              if (delta > 0) controller.recordBytes(delta);
              progress.style.width = Math.min(100, received.reduce((sum, value) => sum + value, 0) / Math.max(file.size, 1) * 100) + "%";
            }, session, cancelToken);
          const delta = chunk.size - received[index];
          received[index] = chunk.size;
          if (delta > 0) controller.recordBytes(delta);
          progress.style.width = Math.min(100, received.reduce((sum, value) => sum + value, 0) / Math.max(file.size, 1) * 100) + "%";
        } catch (error) {
          failed ||= error;
          throw error;
        }
      }, cancelToken));
      const results = await Promise.allSettled(jobs);
      const failure = results.find(result => result.status === "rejected" && !result.reason?.canceledByPeer && !result.reason?.canceled);
      if (cancelToken.cancelled) throw { canceled: true };
      if (failure) throw failed || failure.reason;
    }
    function newUploadRequestId() {
      if (crypto.randomUUID) return crypto.randomUUID().replaceAll("-", "");
      const bytes = new Uint8Array(16);
      crypto.getRandomValues(bytes);
      return Array.from(bytes, value => value.toString(16).padStart(2, "0")).join("");
    }
    function createUploadCard(file) {
      const state = document.createElement("div");
      state.className = "upload-state";
      const header = document.createElement("div");
      header.className = "upload-header";
      const fileName = document.createElement("div");
      fileName.className = "upload-file-name";
      fileName.textContent = file.name;
      const status = document.createElement("div");
      status.className = "upload-status";
      status.dataset.state = "uploading";
      const cancel = document.createElement("button");
      cancel.className = "upload-cancel";
      cancel.type = "button";
      cancel.textContent = "×";
      cancel.setAttribute("aria-label", text[language].cancelUpload);
      cancel.title = text[language].cancelUpload;
      const cancelToken = { cancelled: false, requests: new Set(), waiters: new Set(), controllers: new Set() };
      cancel.addEventListener("click", event => {
        event.stopPropagation();
        if (status.dataset.state === "uploading" && !cancelToken.cancelled) {
          cancelToken.cancelled = true;
          fileConcurrencyController?.cancel(cancelToken);
          for (const controller of cancelToken.controllers) controller.cancel(cancelToken);
          for (const request of [...cancelToken.requests]) request.abort();
          for (const wake of [...cancelToken.waiters]) wake();
        }
        state.remove();
        if (!$("uploadStates").childElementCount) $("uploadStates").hidden = true;
      });
      header.append(fileName, status);
      const track = document.createElement("div");
      track.className = "progress-track";
      const progress = document.createElement("div");
      progress.className = "progress-value";
      track.append(progress);
      state.append(header, track, cancel);
      $("uploadStates").append(state);
      $("uploadStates").hidden = false;
      return { state, status, progress, cancelToken };
    }
    function setUploadCardError(card, key) {
      card.status.dataset.state = "failed";
      card.status.dataset.messageKey = key;
      card.status.textContent = translate(key);
    }
    async function uploadOneFile(file, card, concurrencyController, uploadLifetimeHours, uploadDownloadCount) {
      let session = null;
      const cancelToken = card.cancelToken;
      let chunkController = null;
      try {
        const requestId = newUploadRequestId();
        const chunkSize = policy.enableChunkedUpload ? 2 * 1024 * 1024 : Math.max(1, file.size);
        const init = await sendUploadWithRetry("POST", "/api/uploads/init", JSON.stringify({
          requestId, fileName: file.name, fileSize: file.size,
          lifetimeHours: uploadLifetimeHours, downloadCount: uploadDownloadCount, chunkSize
        }), { "Content-Type": "application/json" }, null, null, cancelToken);
        session = JSON.parse(init.text);
        if (cancelToken.cancelled) throw { canceled: true };
        chunkConcurrencyController ??= createChunkConcurrencyController(bytes => concurrencyController.recordBytes(bytes));
        chunkController = chunkConcurrencyController;
        cancelToken.controllers.add(chunkController);
        await uploadChunks(file, session, chunkController, card.progress, cancelToken);

        const completed = await sendUploadWithRetry("POST", `/api/uploads/${session.uploadId}/complete`, null,
          { "X-Upload-Token": session.uploadToken }, null, session, cancelToken);
        const result = JSON.parse(completed.text);
        const uploadedAt = Date.parse(result.uploadedAtUtc);
        const expiresAt = Date.parse(result.expiresAtUtc);
        const customAddress = policy.customDownloadAddress || "";
        const customHasProtocol = /^https?:\/\//i.test(customAddress) || customAddress.startsWith("//");
        const customPrefix = customHasProtocol ? "" : window.location.protocol + "//";
        const url = customAddress
          ? customPrefix + customAddress + "/d/" + result.code
          : new URL("/d/" + result.code, window.location.origin).href;
        records.unshift({ fileName: result.fileName, url, uploadedAt, expiresAt });
        renderRecords();
        card.status.dataset.state = "complete";
        card.status.textContent = text[language].uploadingDone;
        card.progress.style.width = "100%";
      } catch (error) {
        if (session && session.uploadId && session.uploadToken) {
          try { await sendUploadRequest("DELETE", `/api/uploads/${session.uploadId}`, null,
            { "X-Upload-Token": session.uploadToken }); } catch {}
        }
        if (cancelToken.cancelled || error?.canceled) return;
        let errorCode = "";
        try { errorCode = JSON.parse(error.text || "{}").error || ""; } catch {}
        const key = error.status === 413 || errorCode === "file_too_large" ? "tooLarge"
          : errorCode === "invalid_lifetime" ? "invalidLifetime"
          : errorCode === "invalid_download_count" ? "invalidDownloadCount"
          : errorCode === "one_file_required" ? "oneFileRequired"
          : errorCode === "multipart_required" ? "multipartRequired" : "uploadFailed";
        setUploadCardError(card, key);
        if (key === "tooLarge") showFeedback(key);
      } finally {
        if (chunkController) cancelToken.controllers.delete(chunkController);
      }
    }
    async function uploadFiles(selectedFiles) {
      const files = Array.from(selectedFiles || []);
      $("fileInput").value = "";
      clearFeedback();
      if (!files.length) { showFeedback("chooseFile"); return; }
      if (!policy) { showFeedback("uploadFailed"); return; }
      let uploadLifetimeHours = policy.lifetimeHours;
      if (policy.allowCustomLifetime) {
        const rawLifetime = customLifetimeValue.trim();
        if (rawLifetime) {
          const requested = Number(rawLifetime);
          if (!Number.isInteger(requested) || requested < 1 || requested > policy.lifetimeHours) {
            showFeedback("invalidLifetime"); return;
          }
          uploadLifetimeHours = requested;
        }
      } else if ((policy.lifetimeOptionsHours || []).length > 1) {
        uploadLifetimeHours = selectedLifetimeHours || policy.lifetimeHours;
      }
      let uploadDownloadCount = null;
      if (policy.allowCustomDownloadCount) {
        const rawCount = customDownloadCountValue.trim();
        if (rawCount) {
          const requested = Number(rawCount);
          if (!Number.isSafeInteger(requested) || requested < 1) { showFeedback("invalidDownloadCount"); return; }
          uploadDownloadCount = requested;
        }
      }

      const validCards = [];
      for (const file of files) {
        if (file.size > policy.maxFileBytes) {
          showFeedback("tooLarge");
        } else validCards.push({ file, card: createUploadCard(file) });
      }
      if (!validCards.length) return;

      await Promise.all(validCards.map(({ file, card }) =>
        fileConcurrencyController.run(
          () => uploadOneFile(file, card, fileConcurrencyController, uploadLifetimeHours, uploadDownloadCount),
          card.cancelToken
        ).catch(error => { if (!card.cancelToken.cancelled) throw error; })
      ));
    }
    const fileInput = $("fileInput");
    const zone = $("dropZone");
    $("selectButton").addEventListener("click", event => { event.stopPropagation(); fileInput.click(); });
    zone.addEventListener("click", event => { if (!event.target.closest("button")) fileInput.click(); });
    zone.addEventListener("keydown", event => {
      if ((event.key === "Enter" || event.key === " ") && event.target === zone) { event.preventDefault(); fileInput.click(); }
    });
    fileInput.addEventListener("change", () => uploadFiles(fileInput.files));
    zone.addEventListener("dragover", event => { event.preventDefault(); zone.classList.add("dragging"); });
    zone.addEventListener("dragleave", event => { if (!zone.contains(event.relatedTarget)) zone.classList.remove("dragging"); });
    zone.addEventListener("drop", event => {
      event.preventDefault();
      zone.classList.remove("dragging");
      uploadFiles(event.dataTransfer.files);
    });

    records = readRecords();
    renderRecords();
    setInterval(renderRecords, 60000);
    applyLanguage();
    applyTheme();
    if (document.body.dataset.serverVerify) showServerError(document.body.dataset.serverVerify);
    loadPolicy();
  })();
  </script>
<!--CUSTOM_SCRIPT-->
</body>
</html>
""";

        public async Task StartAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            var dataDirectory = AppSettings.ResolveStoragePath(settings.StoragePath);
            Directory.CreateDirectory(dataDirectory);
            CleanupOrphanedUploadFiles(dataDirectory);
            var repository = new ShareRepository(dataDirectory);
            await repository.InitializeAsync(cancellationToken);
            var maxFileBytes = (long)settings.EffectiveMaxFileSizeMb * 1024 * 1024;
            var maxLifetimeHours = settings.EffectiveMaxLifetimeHours;
            var webIcon = AppIconAssets.ResolveWebIcon(settings);
            var policy = new WebUploadPolicy(maxFileBytes, maxLifetimeHours,
                settings.AllowVisitorCustomLifetime,
                (settings.PresetLifetimeHours ?? Array.Empty<int?>())
                    .Where(hours => hours is > 0 && hours < maxLifetimeHours)
                    .Select(hours => hours!.Value).Distinct().OrderBy(hours => hours).Take(5).ToArray(),
                string.IsNullOrWhiteSpace(settings.WebDisplayName) ? "<b>FrostPeak</b> Relayer" : settings.WebDisplayName,
                    settings.EffectiveCustomDownloadAddress,
                    settings.UseDeduplication, settings.MaxUploadSpeedMbps, settings.EnableChunkedUpload,
                    settings.EffectiveMaxConcurrentUploads, settings.MaxDownloadSpeedMbps, settings.MaxConcurrentDownloads,
                    settings.AllowVisitorCustomDownloadCount,
                    new IpRestrictionPolicy(settings.IpRestrictionMode,
                        IpRestrictionRules.ParseEntries(settings.IpRestrictionEntries)),
                    settings.EnableCustomCss, settings.CustomCss ?? "<style></style>",
                    settings.EnableCustomScript, settings.CustomScript ?? "<script></script>",
                    webIcon.Bytes, webIcon.MimeType);
            var maxRequestBytes = maxFileBytes + RequestOverheadBytes;
            var bindAddress = IPAddress.Parse(settings.EffectiveListenIp);
            var builder = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging => logging.ClearProviders())
                .UseConsoleLifetime(options => options.SuppressStatusMessages = true)
                .ConfigureWebHostDefaults(web =>
                {
                    web.UseKestrel()
                    .ConfigureKestrel(options =>
                    {
                        options.Limits.MaxRequestBodySize = maxRequestBytes;
                        options.Listen(bindAddress, settings.EffectivePort, listener => listener.Use(next => async connection =>
                        {
                            var remoteAddress = (connection.RemoteEndPoint as IPEndPoint)?.Address;
                            if (!policy.IpRestriction.Allows(remoteAddress))
                            {
                                connection.Abort(new ConnectionAbortedException("IP access rejected."));
                                return;
                            }
                            await next(connection);
                        }));
                    })
                        .ConfigureServices(services =>
                            services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxRequestBytes))
                        .Configure(app => app.Run(context => HandleRequestAsync(context, repository, dataDirectory, policy, _uploadSessions, _uploadSessionsSync)));
                });

            _host = builder.Build();
            await _host.StartAsync(cancellationToken);
            _repository = repository;
            _cleanupCancellation = new CancellationTokenSource();
            _cleanupTask = CleanupLoopAsync(repository, _uploadSessions, _cleanupCancellation.Token);
        }

        public async Task StopAsync()
        {
            _cleanupCancellation?.Cancel();
            if (_cleanupTask is not null)
            {
                try { await _cleanupTask; } catch (OperationCanceledException) { }
                _cleanupTask = null;
            }
            _cleanupCancellation?.Dispose();
            _cleanupCancellation = null;
            if (_host is not null)
            {
                await _host.StopAsync(TimeSpan.FromSeconds(5));
                _host.Dispose();
                _host = null;
            }
            _repository = null;
        }

        private static async Task CleanupLoopAsync(ShareRepository repository,
            ConcurrentDictionary<string, UploadSession> uploadSessions, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try { await repository.RemoveExpiredAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                foreach (var (id, session) in uploadSessions)
                {
                    if (session.LastActivityUtc > DateTime.UtcNow.Subtract(UploadSessionIdleLifetime)
                        || Volatile.Read(ref session.ActiveRequests) != 0 || !session.CompletionGate.Wait(0)) continue;
                    try
                    {
                        if (Volatile.Read(ref session.ActiveRequests) == 0
                            && session.LastActivityUtc <= DateTime.UtcNow.Subtract(UploadSessionIdleLifetime)
                            && uploadSessions.TryGetValue(id, out var current) && ReferenceEquals(current, session)
                            && uploadSessions.TryRemove(id, out _))
                        {
                            session.DisposeThrottleGate();
                            if (session.Result is null) TryDelete(session.FilePath);
                        }
                    }
                    finally { session.CompletionGate.Release(); }
                }
            }
        }

        private static void CleanupOrphanedUploadFiles(string dataDirectory)
        {
            try
            {
                foreach (var filePath in Directory.EnumerateFiles(dataDirectory, ".upload-*.tmp", SearchOption.TopDirectoryOnly))
                    TryDelete(filePath);
            }
            catch
            {
            }
        }

        private static async Task HandleRequestAsync(HttpContext context, ShareRepository repository, string dataDirectory,
            WebUploadPolicy policy, ConcurrentDictionary<string, UploadSession> uploadSessions, object uploadSessionsSync)
        {
            var path = context.Request.Path.Value ?? "/";
            if (context.Request.Method == HttpMethods.Get && path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.ContentType = policy.ClientIconMimeType;
                context.Response.Headers["Cache-Control"] = "no-store";
                await context.Response.Body.WriteAsync(policy.ClientIconBytes, context.RequestAborted);
                return;
            }
            if (context.Request.Method == HttpMethods.Get && path == "/")
            {
                await WriteHomePageAsync(context, string.Empty, policy);
                return;
            }
            if (context.Request.Method == HttpMethods.Get && path.Equals("/api/upload-policy", StringComparison.OrdinalIgnoreCase))
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    lifetimeHours = policy.MaxLifetimeHours,
                    maxFileBytes = policy.MaxFileBytes,
                    allowCustomLifetime = policy.AllowCustomLifetime,
                    lifetimeOptionsHours = policy.VisitorLifetimeOptions,
                    allowCustomDownloadCount = policy.AllowCustomDownloadCount,
                    enableChunkedUpload = policy.EnableChunkedUpload,
                    maxConcurrentUploads = policy.MaxConcurrentUploads,
                    brandName = policy.BrandName,
                    customDownloadAddress = policy.CustomDownloadAddress
                },
                    context.RequestAborted);
                return;
            }
            if (context.Request.Method == HttpMethods.Post && path.Equals("/api/uploads", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(context, StatusCodes.Status410Gone, "upload_protocol_replaced");
                return;
            }
            if (context.Request.Method == HttpMethods.Post && path.Equals("/api/uploads/init", StringComparison.OrdinalIgnoreCase))
            {
                await InitializeUploadAsync(context, dataDirectory, policy, uploadSessions, uploadSessionsSync);
                return;
            }
            var uploadSegments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uploadSegments.Length == 4 && uploadSegments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[1].Equals("uploads", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[3].Equals("status", StringComparison.OrdinalIgnoreCase)
                && context.Request.Method == HttpMethods.Get)
            {
                await UploadStatusAsync(context, uploadSegments[2], uploadSessions);
                return;
            }
            if (uploadSegments.Length == 5 && uploadSegments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[1].Equals("uploads", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[3].Equals("chunks", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(uploadSegments[4], NumberStyles.None, CultureInfo.InvariantCulture, out var chunkIndex)
                && context.Request.Method == HttpMethods.Post)
            {
                await ReceiveUploadChunkAsync(context, uploadSegments[2], chunkIndex, policy, uploadSessions);
                return;
            }
            if (uploadSegments.Length == 4 && uploadSegments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[1].Equals("uploads", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[3].Equals("complete", StringComparison.OrdinalIgnoreCase)
                && context.Request.Method == HttpMethods.Post)
            {
                await CompleteUploadAsync(context, uploadSegments[2], repository, policy, uploadSessions);
                return;
            }
            if (uploadSegments.Length == 3 && uploadSegments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && uploadSegments[1].Equals("uploads", StringComparison.OrdinalIgnoreCase)
                && context.Request.Method == HttpMethods.Delete)
            {
                await CancelUploadAsync(context, uploadSegments[2], uploadSessions);
                return;
            }
            if ((context.Request.Method == HttpMethods.Get || context.Request.Method == HttpMethods.Head)
                && path.StartsWith("/d/", StringComparison.OrdinalIgnoreCase))
            {
                await DownloadAsync(context, repository, dataDirectory, path[3..], policy);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            if (path.StartsWith("/d/", StringComparison.OrdinalIgnoreCase))
                await WriteHomePageAsync(context, "missingFile", policy);
            else
                await WriteHomePageAsync(context, "notFound", policy);
        }

        private static async Task InitializeUploadAsync(HttpContext context, string dataDirectory,
            WebUploadPolicy policy, ConcurrentDictionary<string, UploadSession> sessions, object sessionsSync)
        {
            UploadInitRequest? request;
            try { request = await context.Request.ReadFromJsonAsync<UploadInitRequest>(context.RequestAborted); }
            catch (JsonException) { request = null; }
            var expectedChunkSize = request is null ? 0L
                : policy.EnableChunkedUpload ? UploadChunkSize
                : Math.Max(1L, request.FileSize);
            if (request is null || !Guid.TryParseExact(request.RequestId, "N", out _)
                || request.FileSize < 0 || request.FileSize > policy.MaxFileBytes
                || string.IsNullOrWhiteSpace(request.FileName)
                || expectedChunkSize < 0 || request.ChunkSize != expectedChunkSize)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest,
                    request?.FileSize > policy.MaxFileBytes ? "file_too_large" : "invalid_upload");
                return;
            }
            if (request.LifetimeHours < 1 || request.LifetimeHours > policy.MaxLifetimeHours
                || (!policy.AllowCustomLifetime && !policy.VisitorLifetimeOptions.Contains(request.LifetimeHours)))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_lifetime");
                return;
            }
            var downloadCount = policy.AllowCustomDownloadCount ? request.DownloadCount : null;
            if (downloadCount is <= 0)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_download_count");
                return;
            }

            var id = request.RequestId.ToLowerInvariant();
            UploadSession session;
            lock (sessionsSync)
            {
                if (sessions.TryGetValue(id, out var existing))
                {
                    if (existing.FileSize != request.FileSize || existing.ChunkSize != request.ChunkSize
                        || existing.LifetimeHours != request.LifetimeHours
                        || existing.MaxDownloadCount != downloadCount
                        || !string.Equals(existing.FileName, SanitizeFileName(request.FileName), StringComparison.Ordinal))
                    {
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        return;
                    }
                    session = existing;
                }
                else
                {
                    var path = Path.Combine(dataDirectory, $".upload-{id}.tmp");
                    using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    session = new UploadSession(id, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), path,
                        SanitizeFileName(request.FileName), request.FileSize, request.ChunkSize,
                        request.LifetimeHours, downloadCount,
                        (int)Math.Ceiling(request.FileSize / (double)request.ChunkSize));
                    sessions[id] = session;
                }
            }

            session.LastActivityUtc = DateTime.UtcNow;
            await context.Response.WriteAsJsonAsync(new
            {
                uploadId = session.Id,
                uploadToken = session.Token,
                chunkSize = session.ChunkSize,
                chunkCount = session.ChunkCount
            }, context.RequestAborted);
        }

        private static async Task ReceiveUploadChunkAsync(HttpContext context, string id, int index,
            WebUploadPolicy policy, ConcurrentDictionary<string, UploadSession> sessions)
        {
            if (!sessions.TryGetValue(id, out var session)
                || !string.Equals(context.Request.Headers["X-Upload-Token"], session.Token, StringComparison.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "upload_session_not_found");
                return;
            }
            session.LastActivityUtc = DateTime.UtcNow;
            if (index < 0 || index >= session.ChunkCount)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_upload_chunk");
                return;
            }
            var offset = (long)index * session.ChunkSize;
            var expectedLength = Math.Min(session.ChunkSize, session.FileSize - offset);
            if (context.Request.ContentLength != expectedLength)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_upload_chunk");
                return;
            }

            var chunkGate = session.AcquireChunkGate(index);
            var gateEntered = false;
            try
            {
                await chunkGate.WaitAsync(context.RequestAborted);
                gateEntered = true;
                Interlocked.Increment(ref session.ActiveRequests);
                try
                {
                    if (!sessions.TryGetValue(id, out var current) || !ReferenceEquals(current, session))
                    {
                        await WriteErrorAsync(context, StatusCodes.Status404NotFound, "upload_session_not_found");
                        return;
                    }
                    bool alreadyCompleted;
                    bool alreadyAccepted;
                    lock (session.SyncRoot)
                    {
                        alreadyCompleted = session.Result is not null;
                        alreadyAccepted = session.AcceptedChunks.Contains(index);
                    }
                    if (alreadyCompleted)
                    {
                        await WriteErrorAsync(context, StatusCodes.Status409Conflict, "upload_already_completed");
                        return;
                    }
                    if (alreadyAccepted)
                    {
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }

                    await using var output = new FileStream(session.FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
                        32768, FileOptions.Asynchronous | FileOptions.RandomAccess);
                    output.Position = offset;
                    var buffer = new byte[32768];
                    var received = 0L;
                    var maxBytesPerSecond = policy.MaxUploadSpeedMbps is int speedMbps && speedMbps > 0
                        ? (long)speedMbps * 1_000_000L / 8L : (long?)null;
                    while (received < expectedLength)
                    {
                        int read;
                        if (maxBytesPerSecond is long limit)
                        {
                            await session.ThrottleGate.WaitAsync(context.RequestAborted);
                            try
                            {
                                read = await context.Request.Body.ReadAsync(
                                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, expectedLength - received)), context.RequestAborted);
                                if (read > 0)
                                {
                                    session.LastActivityUtc = DateTime.UtcNow;
                                    if (!session.ThrottleStarted)
                                    {
                                        session.ThrottleClock.Restart();
                                        session.ThrottleStarted = true;
                                    }
                                    session.ThrottledBytes += read;
                                    var targetElapsed = TimeSpan.FromSeconds(session.ThrottledBytes / (double)limit);
                                    var delay = targetElapsed - session.ThrottleClock.Elapsed;
                                    if (delay > TimeSpan.Zero) await Task.Delay(delay, context.RequestAborted);
                                }
                            }
                            finally { session.ThrottleGate.Release(); }
                        }
                        else
                            read = await context.Request.Body.ReadAsync(
                                buffer.AsMemory(0, (int)Math.Min(buffer.Length, expectedLength - received)), context.RequestAborted);
                        if (read == 0) break;
                        if (maxBytesPerSecond is null) session.LastActivityUtc = DateTime.UtcNow;
                        await output.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                        received += read;
                    }
                    if (received != expectedLength)
                    {
                        await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "incomplete_upload_chunk");
                        return;
                    }
                    await output.FlushAsync(context.RequestAborted);
                    lock (session.SyncRoot) session.AcceptedChunks.Add(index);
                    session.LastActivityUtc = DateTime.UtcNow;
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
                catch (IOException)
                {
                    if (!context.Response.HasStarted)
                        await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "upload_failed");
                }
                finally
                {
                    Interlocked.Decrement(ref session.ActiveRequests);
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            finally
            {
                if (gateEntered) chunkGate.Release();
                session.ReleaseChunkGate(index, chunkGate);
            }
        }

        private static async Task CompleteUploadAsync(HttpContext context, string id, ShareRepository repository,
            WebUploadPolicy policy, ConcurrentDictionary<string, UploadSession> sessions)
        {
            if (!sessions.TryGetValue(id, out var session)
                || !string.Equals(context.Request.Headers["X-Upload-Token"], session.Token, StringComparison.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "upload_session_not_found");
                return;
            }
            await session.CompletionGate.WaitAsync(context.RequestAborted);
            try
            {
                if (!sessions.TryGetValue(id, out var current) || !ReferenceEquals(current, session))
                {
                    await WriteErrorAsync(context, StatusCodes.Status404NotFound, "upload_session_not_found");
                    return;
                }
                session.LastActivityUtc = DateTime.UtcNow;
                if (session.Result is not null)
                {
                    await WriteUploadResultAsync(context, session.Result);
                    return;
                }
                int acceptedCount;
                lock (session.SyncRoot) acceptedCount = session.AcceptedChunks.Count;
                if (acceptedCount != session.ChunkCount || Volatile.Read(ref session.ActiveRequests) != 0)
                {
                    await WriteErrorAsync(context, StatusCodes.Status409Conflict, "upload_incomplete");
                    return;
                }

                await using (var output = new FileStream(session.FilePath, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.Read, 1, FileOptions.Asynchronous))
                    await output.FlushAsync(context.RequestAborted);
                session.Finalizing = true;
                session.Result = await repository.AddAsync(session.FilePath, session.FileName, session.FileSize,
                    session.LifetimeHours, session.MaxDownloadCount, policy.DeduplicateNewUploads,
                    context.RequestAborted);
                session.LastActivityUtc = DateTime.UtcNow;
                session.Finalizing = false;
                session.DisposeThrottleGate();
                await WriteUploadResultAsync(context, session.Result);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                session.Finalizing = false;
            }
            catch (Exception)
            {
                session.Finalizing = false;
                if (!context.Response.HasStarted)
                    await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "upload_failed");
            }
            finally { session.CompletionGate.Release(); }
        }

        private static async Task UploadStatusAsync(HttpContext context, string id,
            ConcurrentDictionary<string, UploadSession> sessions)
        {
            if (!sessions.TryGetValue(id, out var session)
                || !string.Equals(context.Request.Headers["X-Upload-Token"], session.Token, StringComparison.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, "upload_session_not_found");
                return;
            }
            var idleForMs = Math.Max(0, (long)(DateTime.UtcNow - session.LastActivityUtc).TotalMilliseconds);
            await context.Response.WriteAsJsonAsync(new
            {
                idleForMs,
                finalizing = session.Finalizing,
                activeRequests = Volatile.Read(ref session.ActiveRequests)
            }, context.RequestAborted);
        }

        private static Task WriteUploadResultAsync(HttpContext context, ShareFile result) =>
            context.Response.WriteAsJsonAsync(new
            {
                code = result.Code,
                fileName = result.FileName,
                size = result.Size,
                uploadedAtUtc = result.UploadedAtUtc,
                expiresAtUtc = result.ExpiresAtUtc
            }, context.RequestAborted);

        private static async Task CancelUploadAsync(HttpContext context, string id,
            ConcurrentDictionary<string, UploadSession> sessions)
        {
            if (!sessions.TryGetValue(id, out var session)
                || !string.Equals(context.Request.Headers["X-Upload-Token"], session.Token, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            await session.CompletionGate.WaitAsync(context.RequestAborted);
            try
            {
                if (Volatile.Read(ref session.ActiveRequests) != 0)
                {
                    await WriteErrorAsync(context, StatusCodes.Status409Conflict, "upload_in_progress");
                    return;
                }
                if (session.Result is null && sessions.TryRemove(id, out var removed))
                {
                    removed.DisposeThrottleGate();
                    TryDelete(removed.FilePath);
                }
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            }
            finally { session.CompletionGate.Release(); }
        }

        private static async Task DownloadAsync(HttpContext context, ShareRepository repository, string dataDirectory,
            string code, WebUploadPolicy policy)
        {
            if (code.Length != 32 || code.Any(character => !char.IsAsciiLetterOrDigit(character)))
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHomePageAsync(context, "missingFile", policy);
                return;
            }

            var acquisition = await repository.AcquireDownloadAsync(code, policy.MaxConcurrentDownloads,
                context.Request.Method != HttpMethods.Head, context.RequestAborted);
            if (acquisition.Status == DownloadAcquireStatus.CountExhausted)
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHomePageAsync(context, "countExhausted", policy);
                return;
            }
            if (acquisition.Status == DownloadAcquireStatus.NotFound)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await WriteHomePageAsync(context, "missingFile", policy);
                return;
            }
            if (acquisition.Status == DownloadAcquireStatus.LimitReached)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers["Retry-After"] = "1";
                await WriteHomePageAsync(context, "busy", policy);
                return;
            }
            if (acquisition.Lease is null)
            {
                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHomePageAsync(context, acquisition.Status == DownloadAcquireStatus.Unavailable
                    ? "missingFile" : "expired", policy);
                return;
            }
            var downloadLease = acquisition.Lease;
            await using var leaseScope = downloadLease;
            var file = downloadLease.File;

            var filePath = Path.Combine(dataDirectory, file.StoredName);
            if (!File.Exists(filePath))
            {
                await repository.RemoveAsync(file.Code, context.RequestAborted);
                context.Response.StatusCode = StatusCodes.Status410Gone;
                await WriteHomePageAsync(context, "missingFile", policy);
                return;
            }

            var start = 0L;
            var length = file.Size;
            var rangeHeader = context.Request.Headers.Range.ToString();
            var rangeState = ParseRange(rangeHeader, file.Size, out start, out length);
            if (rangeState == RangeState.Unsatisfiable)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers["Content-Range"] = $"bytes */{file.Size}";
                return;
            }
            context.Response.Headers["Accept-Ranges"] = "bytes";
            if (rangeState == RangeState.Valid)
            {
                context.Response.StatusCode = StatusCodes.Status206PartialContent;
                context.Response.Headers["Content-Range"] = $"bytes {start}-{start + length - 1}/{file.Size}";
            }

            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = length;
            var fallbackName = new string(file.FileName.Where(character =>
                character is >= ' ' and <= '~' && character != '"' && character != '\\').ToArray());
            if (string.IsNullOrWhiteSpace(fallbackName)) fallbackName = "download";
            context.Response.Headers["Content-Disposition"] =
                $"attachment; filename=\"{fallbackName}\"; filename*=UTF-8''{Uri.EscapeDataString(file.FileName)}";
            if (context.Request.Method == HttpMethods.Head) return;

            await using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            input.Position = start;
            var maxBytesPerSecond = policy.MaxDownloadSpeedMbps is int speedMbps && speedMbps > 0
                ? (long)speedMbps * 1_000_000L / 8L : (long?)null;
            await CopyRangeAsync(input, context.Response.Body, length, maxBytesPerSecond, context.RequestAborted);
            downloadLease.MarkCompleted();
        }

        private static async Task CopyRangeAsync(Stream input, Stream output, long length,
            long? maxBytesPerSecond, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            var startedAt = Stopwatch.GetTimestamp();
            long sentBytes = 0;
            while (length > 0)
            {
                var chunkSize = maxBytesPerSecond.HasValue ? 16 * 1024 : buffer.Length;
                var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(chunkSize, length)), cancellationToken);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                length -= read;
                if (maxBytesPerSecond is > 0 && length > 0)
                {
                    sentBytes += read;
                    var expectedTicks = (double)sentBytes / maxBytesPerSecond.Value * Stopwatch.Frequency;
                    var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
                    var delayTicks = expectedTicks - elapsedTicks;
                    if (delayTicks > 0)
                    {
                        var delay = TimeSpan.FromSeconds(delayTicks / Stopwatch.Frequency);
                        await Task.Delay(delay, cancellationToken);
                    }
                }
            }
        }

        private enum RangeState { None, Valid, Unsatisfiable }

        private static RangeState ParseRange(string value, long fileSize, out long start, out long length)
        {
            start = 0;
            length = fileSize;
            if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || value.Contains(','))
                return RangeState.None;
            var parts = value[6..].Split('-', 2);
            if (parts.Length != 2) return RangeState.None;
            if (parts[0].Length == 0)
            {
                if (!long.TryParse(parts[1], out var suffix) || suffix <= 0) return RangeState.None;
                if (fileSize == 0) return RangeState.Unsatisfiable;
                length = Math.Min(suffix, fileSize);
                start = fileSize - length;
                return RangeState.Valid;
            }
            if (!long.TryParse(parts[0], out start) || start < 0) return RangeState.None;
            if (start >= fileSize) return RangeState.Unsatisfiable;
            var end = fileSize - 1;
            if (parts[1].Length > 0 && (!long.TryParse(parts[1], out end) || end < start))
                return RangeState.None;
            end = Math.Min(end, fileSize - 1);
            length = end - start + 1;
            return RangeState.Valid;
        }

        private static async Task WriteHomePageAsync(HttpContext context, string error, WebUploadPolicy policy)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers["Cache-Control"] = "no-store";
            var customCss = policy.EnableCustomCss && !string.IsNullOrEmpty(policy.CustomCss)
                ? RemoveExternalCssReferences(policy.CustomCss)
                : string.Empty;
            var customScript = policy.EnableCustomScript && !string.IsNullOrEmpty(policy.CustomScript)
                ? policy.CustomScript
                : string.Empty;
            var faviconVersion = Convert.ToHexString(SHA256.HashData(policy.ClientIconBytes))[..12];
            var page = HomePage.Replace("href=\"/favicon.ico\"", $"href=\"/favicon.ico?v={faviconVersion}\"", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(error))
                page = page.Replace("<body>", $"<body data-server-verify=\"{error}\">", StringComparison.Ordinal);
            page = InjectCustomMarkup(page, customCss, customScript);
            await context.Response.WriteAsync(page, context.RequestAborted);
        }

        private static string InjectCustomMarkup(string page, string customCss, string customScript)
        {
            const string cssMarker = "<!--CUSTOM_CSS-->";
            const string scriptMarker = "<!--CUSTOM_SCRIPT-->";
            var cssIndex = page.IndexOf(cssMarker, StringComparison.Ordinal);
            var scriptIndex = page.IndexOf(scriptMarker, StringComparison.Ordinal);
            if (cssIndex < 0 && scriptIndex < 0) return page;
            if (cssIndex >= 0 && scriptIndex >= 0 && cssIndex < scriptIndex)
            {
                var builder = new StringBuilder(page.Length + customCss.Length + customScript.Length);
                builder.Append(page, 0, cssIndex);
                builder.Append(customCss);
                var betweenStart = cssIndex + cssMarker.Length;
                builder.Append(page, betweenStart, scriptIndex - betweenStart);
                builder.Append(customScript);
                builder.Append(page, scriptIndex + scriptMarker.Length, page.Length - scriptIndex - scriptMarker.Length);
                return builder.ToString();
            }
            return page
                .Replace(cssMarker, customCss, StringComparison.Ordinal)
                .Replace(scriptMarker, customScript, StringComparison.Ordinal);
        }

        private static string RemoveExternalCssReferences(string css)
        {
            var withoutLinks = Regex.Replace(css, @"(?is)<link\b[^>]*>", string.Empty);
            return Regex.Replace(withoutLinks,
                @"(?is)@import\s+(?:url\(\s*)?['""']?https?://[^'""\s;)]+['""']?\s*\)?[^;]*;",
                string.Empty);
        }

        private static Task WriteErrorAsync(HttpContext context, int statusCode, string code)
        {
            context.Response.StatusCode = statusCode;
            return context.Response.WriteAsJsonAsync(new { error = code }, context.RequestAborted);
        }

        private static string SanitizeFileName(string? value)
        {
            var normalized = (value ?? string.Empty).Replace('\\', '/');
            var fileName = normalized[(normalized.LastIndexOf('/') + 1)..];
            var clean = new string(fileName.Where(character => !char.IsControl(character)).ToArray()).Trim();
            return string.IsNullOrWhiteSpace(clean) ? "file" : clean;
        }

        internal static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    internal sealed record ShareFile(long FileId, string Code, string StoredName, string FileName, long Size,
        DateTimeOffset UploadedAtUtc, DateTimeOffset ExpiresAtUtc, long? MaxDownloadCount = null,
        long DownloadsCompleted = 0, long ActiveDownloads = 0);

    internal enum DownloadAcquireStatus { Acquired, NotFound, Expired, Unavailable, LimitReached, CountExhausted }
    internal sealed record DownloadAcquireResult(DownloadAcquireStatus Status, ShareDownloadLease? Lease = null);

    internal sealed class ShareDownloadLease : IAsyncDisposable
    {
        private ShareRepository? _repository;
        private readonly bool _countReserved;
        private bool _completed;
        public ShareFile File { get; }

        public ShareDownloadLease(ShareRepository repository, ShareFile file, bool countReserved)
        {
            _repository = repository;
            File = file;
            _countReserved = countReserved;
        }

        public void MarkCompleted() => _completed = true;

        public async ValueTask DisposeAsync()
        {
            var repository = Interlocked.Exchange(ref _repository, null);
            if (repository is not null)
                await repository.ReleaseDownloadAsync(File.FileId, File.Code, _countReserved, _completed);
        }
    }

    internal sealed class ShareRepository
    {
        private readonly string _storageDirectory;
        private readonly string _connectionString;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<long, int> _activeDownloads = new();
        private readonly Dictionary<string, int> _activeDownloadsByCode = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<long> _pendingDeletion = new();
        private const string CodeAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

        public ShareRepository(string storageDirectory)
        {
            _storageDirectory = storageDirectory;
            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(storageDirectory, "relayer.sqlite3"),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString();
        }

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    CREATE TABLE IF NOT EXISTS Files (
                        FileId INTEGER PRIMARY KEY AUTOINCREMENT,
                        ContentHash TEXT NULL,
                        StoredName TEXT NOT NULL UNIQUE,
                        FileSize INTEGER NOT NULL,
                        DedupEligible INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE INDEX IF NOT EXISTS IX_Files_ContentHash ON Files(ContentHash, DedupEligible);
                    CREATE TABLE IF NOT EXISTS Shares (
                        Code TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                        StoredName TEXT NOT NULL,
                        FileName TEXT NOT NULL,
                        FileSize INTEGER NOT NULL,
                        UploadedAtUtc INTEGER NOT NULL,
                        ExpiresAtUtc INTEGER NOT NULL,
                        FileId INTEGER NULL,
                        MaxDownloadCount INTEGER NULL,
                        DownloadCount INTEGER NOT NULL DEFAULT 0,
                        ActiveDownloads INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE INDEX IF NOT EXISTS IX_Shares_ExpiresAtUtc ON Shares(ExpiresAtUtc);
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            var hasFileId = false;
            var hasMaxDownloadCount = false;
            var hasDownloadCount = false;
            var hasActiveDownloads = false;
            await using (var columns = connection.CreateCommand())
            {
                columns.CommandText = "PRAGMA table_info(Shares);";
                await using var reader = await columns.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    if (string.Equals(reader.GetString(1), "FileId", StringComparison.OrdinalIgnoreCase)) hasFileId = true;
                    else if (string.Equals(reader.GetString(1), "MaxDownloadCount", StringComparison.OrdinalIgnoreCase)) hasMaxDownloadCount = true;
                    else if (string.Equals(reader.GetString(1), "DownloadCount", StringComparison.OrdinalIgnoreCase)) hasDownloadCount = true;
                    else if (string.Equals(reader.GetString(1), "ActiveDownloads", StringComparison.OrdinalIgnoreCase)) hasActiveDownloads = true;
            }
            if (!hasFileId)
            {
                await using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE Shares ADD COLUMN FileId INTEGER NULL;";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
            if (!hasMaxDownloadCount || !hasDownloadCount || !hasActiveDownloads)
            {
                await using var alter = connection.CreateCommand();
                var additions = new List<string>();
                if (!hasMaxDownloadCount) additions.Add("ALTER TABLE Shares ADD COLUMN MaxDownloadCount INTEGER NULL;");
                if (!hasDownloadCount) additions.Add("ALTER TABLE Shares ADD COLUMN DownloadCount INTEGER NOT NULL DEFAULT 0;");
                if (!hasActiveDownloads) additions.Add("ALTER TABLE Shares ADD COLUMN ActiveDownloads INTEGER NOT NULL DEFAULT 0;");
                alter.CommandText = string.Join(Environment.NewLine, additions);
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
            await using (var resetReservations = connection.CreateCommand())
            {
                resetReservations.CommandText = "UPDATE Shares SET ActiveDownloads = 0;";
                await resetReservations.ExecuteNonQueryAsync(cancellationToken);
            }
            await using (var index = connection.CreateCommand())
            {
                index.CommandText = "CREATE INDEX IF NOT EXISTS IX_Shares_FileId ON Shares(FileId);";
                await index.ExecuteNonQueryAsync(cancellationToken);
            }

            await MigrateExistingSharesAsync(connection, cancellationToken);
            await RemoveExpiredAsync(cancellationToken);
        }

        private async Task MigrateExistingSharesAsync(SqliteConnection connection, CancellationToken cancellationToken)
        {
            var legacy = new List<(string Code, string StoredName, string FileName, long Size,
                long UploadedAt, long ExpiresAt)>();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT Code, StoredName, FileName, FileSize, UploadedAtUtc, ExpiresAtUtc FROM Shares WHERE FileId IS NULL;";
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    legacy.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                        reader.GetInt64(4), reader.GetInt64(5)));
            }

            foreach (var share in legacy)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                long fileId;
                await using (var insertFile = connection.CreateCommand())
                {
                    insertFile.Transaction = (SqliteTransaction)transaction;
                    insertFile.CommandText = "INSERT INTO Files (ContentHash, StoredName, FileSize, DedupEligible) VALUES ($hash, $stored, $size, 0); SELECT last_insert_rowid();";
                    insertFile.Parameters.AddWithValue("$hash", DBNull.Value);
                    insertFile.Parameters.AddWithValue("$stored", share.StoredName);
                    insertFile.Parameters.AddWithValue("$size", share.Size);
                    fileId = Convert.ToInt64(await insertFile.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                }
                await using (var updateShare = connection.CreateCommand())
                {
                    updateShare.Transaction = (SqliteTransaction)transaction;
                    updateShare.CommandText = "UPDATE Shares SET FileId = $fileId WHERE Code = $code COLLATE NOCASE;";
                    updateShare.Parameters.AddWithValue("$fileId", fileId);
                    updateShare.Parameters.AddWithValue("$code", share.Code);
                    await updateShare.ExecuteNonQueryAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
            }
        }

        public async Task<ShareFile> AddAsync(string tempPath, string fileName, long size, int lifetimeHours,
            int? maxDownloadCount, bool deduplicate, CancellationToken cancellationToken)
        {
            string contentHash;
            await using (var input = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                contentHash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));

            await _gate.WaitAsync(cancellationToken);
            string? newlyCreatedPath = null;
            var reusedExistingFile = false;
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                long fileId = 0;
                string storedName;
                long storedSize;
                if (deduplicate)
                {
                    await using var find = connection.CreateCommand();
                    find.Transaction = (SqliteTransaction)transaction;
                    find.CommandText = "SELECT FileId, StoredName, FileSize FROM Files WHERE ContentHash = $hash AND DedupEligible = 1 LIMIT 1;";
                    find.Parameters.AddWithValue("$hash", contentHash);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken)
                        && System.IO.File.Exists(Path.Combine(_storageDirectory, reader.GetString(1))))
                    {
                        fileId = reader.GetInt64(0);
                        storedName = reader.GetString(1);
                        storedSize = reader.GetInt64(2);
                        reusedExistingFile = true;
                    }
                    else
                    {
                        storedName = "blob-" + Guid.NewGuid().ToString("N") + ".bin";
                        storedSize = size;
                    }
                }
                else
                {
                    storedName = "blob-" + Guid.NewGuid().ToString("N") + ".bin";
                    storedSize = size;
                }

                if (!reusedExistingFile)
                {
                    newlyCreatedPath = Path.Combine(_storageDirectory, storedName);
                    System.IO.File.Move(tempPath, newlyCreatedPath);
                    await using var insertFile = connection.CreateCommand();
                    insertFile.Transaction = (SqliteTransaction)transaction;
                    insertFile.CommandText = "INSERT INTO Files (ContentHash, StoredName, FileSize, DedupEligible) VALUES ($hash, $stored, $size, $eligible); SELECT last_insert_rowid();";
                    insertFile.Parameters.AddWithValue("$hash", contentHash);
                    insertFile.Parameters.AddWithValue("$stored", storedName);
                    insertFile.Parameters.AddWithValue("$size", size);
                    insertFile.Parameters.AddWithValue("$eligible", deduplicate ? 1 : 0);
                    fileId = Convert.ToInt64(await insertFile.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                }

                var code = CreateCode();
                var uploadedAt = DateTimeOffset.UtcNow;
                var expiresAt = uploadedAt.AddHours(lifetimeHours);
                await using (var insertShare = connection.CreateCommand())
                {
                    insertShare.Transaction = (SqliteTransaction)transaction;
                    insertShare.CommandText = """
                        INSERT INTO Shares (Code, StoredName, FileName, FileSize, UploadedAtUtc, ExpiresAtUtc, FileId,
                            MaxDownloadCount, DownloadCount, ActiveDownloads)
                        VALUES ($code, $stored, $name, $size, $uploaded, $expires, $fileId, $maxCount, 0, 0);
                        """;
                    insertShare.Parameters.AddWithValue("$code", code);
                    insertShare.Parameters.AddWithValue("$stored", storedName);
                    insertShare.Parameters.AddWithValue("$name", fileName);
                    insertShare.Parameters.AddWithValue("$size", storedSize);
                    insertShare.Parameters.AddWithValue("$uploaded", uploadedAt.ToUnixTimeMilliseconds());
                    insertShare.Parameters.AddWithValue("$expires", expiresAt.ToUnixTimeMilliseconds());
                    insertShare.Parameters.AddWithValue("$fileId", fileId);
                    insertShare.Parameters.AddWithValue("$maxCount", (object?)maxDownloadCount ?? DBNull.Value);
                    await insertShare.ExecuteNonQueryAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
                if (reusedExistingFile) RelayerWebHost.TryDelete(tempPath);
                return new ShareFile(fileId, code, storedName, fileName, storedSize, uploadedAt, expiresAt);
            }
            catch
            {
                if (newlyCreatedPath is not null) RelayerWebHost.TryDelete(newlyCreatedPath);
                throw;
            }
            finally { _gate.Release(); }
        }

        public async Task<DownloadAcquireResult> AcquireDownloadAsync(string code, int? maxConcurrentDownloads,
            bool reserveDownloadCount, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                ShareFile? file;
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT s.Code, s.FileName, s.FileSize, s.UploadedAtUtc, s.ExpiresAtUtc,
                               s.MaxDownloadCount, s.DownloadCount, s.ActiveDownloads,
                               f.FileId, f.StoredName, f.FileSize
                        FROM Shares s LEFT JOIN Files f ON f.FileId = s.FileId
                        WHERE s.Code = $code COLLATE NOCASE LIMIT 1;
                        """;
                    command.Parameters.AddWithValue("$code", code);
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                        return new DownloadAcquireResult(DownloadAcquireStatus.NotFound);
                    var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
                    if (expiresAt <= DateTimeOffset.UtcNow)
                    {
                        file = null;
                    }
                    else if (!reader.IsDBNull(5) && reader.GetInt64(6) >= reader.GetInt64(5))
                    {
                        return new DownloadAcquireResult(DownloadAcquireStatus.CountExhausted);
                    }
                    else if (reader.IsDBNull(8) || reader.IsDBNull(9))
                    {
                        return new DownloadAcquireResult(DownloadAcquireStatus.Unavailable);
                    }
                    else
                    {
                        file = new ShareFile(reader.GetInt64(8), reader.GetString(0), reader.GetString(9), reader.GetString(1),
                            reader.GetInt64(10), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), expiresAt,
                            reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7));
                    }
                }

                if (file is null)
                    return new DownloadAcquireResult(DownloadAcquireStatus.Expired);

                if (!System.IO.File.Exists(Path.Combine(_storageDirectory, file.StoredName)))
                {
                    return new DownloadAcquireResult(DownloadAcquireStatus.Unavailable);
                }

                if (maxConcurrentDownloads is > 0
                    && _activeDownloadsByCode.GetValueOrDefault(file.Code) >= maxConcurrentDownloads.Value)
                    return new DownloadAcquireResult(DownloadAcquireStatus.LimitReached);

                if (reserveDownloadCount && file.MaxDownloadCount.HasValue)
                {
                    await using var reserve = connection.CreateCommand();
                    reserve.CommandText = "UPDATE Shares SET ActiveDownloads = ActiveDownloads + 1 WHERE Code = $code COLLATE NOCASE AND DownloadCount + ActiveDownloads < MaxDownloadCount;";
                    reserve.Parameters.AddWithValue("$code", file.Code);
                    if (await reserve.ExecuteNonQueryAsync(cancellationToken) != 1)
                        return new DownloadAcquireResult(DownloadAcquireStatus.CountExhausted);
                }

                _activeDownloads[file.FileId] = _activeDownloads.GetValueOrDefault(file.FileId) + 1;
                _activeDownloadsByCode[file.Code] = _activeDownloadsByCode.GetValueOrDefault(file.Code) + 1;
                return new DownloadAcquireResult(DownloadAcquireStatus.Acquired,
                    new ShareDownloadLease(this, file, reserveDownloadCount && file.MaxDownloadCount.HasValue));
            }
            finally { _gate.Release(); }
        }

        public async Task ReleaseDownloadAsync(long fileId, string code, bool countReserved, bool completed)
        {
            await _gate.WaitAsync();
            try
            {
                if (_activeDownloads.TryGetValue(fileId, out var count))
                {
                    if (count <= 1) _activeDownloads.Remove(fileId);
                    else _activeDownloads[fileId] = count - 1;
                }
                if (_activeDownloadsByCode.TryGetValue(code, out var codeCount))
                {
                    if (codeCount <= 1) _activeDownloadsByCode.Remove(code);
                    else _activeDownloadsByCode[code] = codeCount - 1;
                }

                await using var connection = await OpenConnectionAsync(CancellationToken.None);
                if (countReserved)
                {
                    await using var finish = connection.CreateCommand();
                    finish.CommandText = completed
                        ? "UPDATE Shares SET ActiveDownloads = MAX(0, ActiveDownloads - 1), DownloadCount = DownloadCount + 1 WHERE Code = $code COLLATE NOCASE;"
                        : "UPDATE Shares SET ActiveDownloads = MAX(0, ActiveDownloads - 1) WHERE Code = $code COLLATE NOCASE;";
                    finish.Parameters.AddWithValue("$code", code);
                    await finish.ExecuteNonQueryAsync(CancellationToken.None);
                }

                var expired = new List<string>();
                await using (var selectExpired = connection.CreateCommand())
                {
                    selectExpired.CommandText = "SELECT Code FROM Shares WHERE FileId = $fileId AND ExpiresAtUtc <= $now;";
                    selectExpired.Parameters.AddWithValue("$fileId", fileId);
                    selectExpired.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await using var reader = await selectExpired.ExecuteReaderAsync(CancellationToken.None);
                    while (await reader.ReadAsync(CancellationToken.None)) expired.Add(reader.GetString(0));
                }
                foreach (var expiredCode in expired)
                    await RemoveShareLockedAsync(connection, expiredCode, fileId, CancellationToken.None);
                await DeleteUnusedFileLockedAsync(connection, fileId, CancellationToken.None);
            }
            finally { _gate.Release(); }
        }

        public async Task RemoveAsync(string code, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                await using var select = connection.CreateCommand();
                select.CommandText = "SELECT FileId FROM Shares WHERE Code = $code COLLATE NOCASE LIMIT 1;";
                select.Parameters.AddWithValue("$code", code);
                var value = await select.ExecuteScalarAsync(cancellationToken);
                if (value is not null && value != DBNull.Value)
                    await RemoveShareLockedAsync(connection, code, Convert.ToInt64(value, CultureInfo.InvariantCulture), cancellationToken);
            }
            finally { _gate.Release(); }
        }

        public async Task RemoveExpiredAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                await using var connection = await OpenConnectionAsync(cancellationToken);
                var expired = new List<(string Code, long FileId)>();
                await using (var select = connection.CreateCommand())
                {
                    select.CommandText = "SELECT Code, FileId FROM Shares WHERE ExpiresAtUtc <= $now;";
                    select.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        if (!reader.IsDBNull(1)) expired.Add((reader.GetString(0), reader.GetInt64(1)));
                }
                foreach (var item in expired)
                    await RemoveShareLockedAsync(connection, item.Code, item.FileId, cancellationToken);

                var unused = new List<long>();
                await using (var select = connection.CreateCommand())
                {
                    select.CommandText = "SELECT f.FileId FROM Files f WHERE NOT EXISTS (SELECT 1 FROM Shares s WHERE s.FileId = f.FileId AND s.ExpiresAtUtc > $now AND (s.MaxDownloadCount IS NULL OR s.DownloadCount < s.MaxDownloadCount OR s.ActiveDownloads > 0));";
                    select.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken)) unused.Add(reader.GetInt64(0));
                }
                foreach (var fileId in unused)
                    await DeleteUnusedFileLockedAsync(connection, fileId, cancellationToken);
            }
            finally { _gate.Release(); }
        }

        private async Task RemoveShareLockedAsync(SqliteConnection connection, string code, long fileId,
            CancellationToken cancellationToken)
        {
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM Shares WHERE Code = $code COLLATE NOCASE;";
            delete.Parameters.AddWithValue("$code", code);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            await DeleteUnusedFileLockedAsync(connection, fileId, cancellationToken);
        }

        private async Task DeleteUnusedFileLockedAsync(SqliteConnection connection, long fileId,
            CancellationToken cancellationToken)
        {
            await using (var referenced = connection.CreateCommand())
            {
                referenced.CommandText = "SELECT 1 FROM Shares WHERE FileId = $fileId AND ExpiresAtUtc > $now AND (MaxDownloadCount IS NULL OR DownloadCount < MaxDownloadCount OR ActiveDownloads > 0) LIMIT 1;";
                referenced.Parameters.AddWithValue("$fileId", fileId);
                referenced.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (await referenced.ExecuteScalarAsync(cancellationToken) is not null)
                {
                    _pendingDeletion.Remove(fileId);
                    return;
                }
            }

            if (_activeDownloads.GetValueOrDefault(fileId) > 0)
            {
                _pendingDeletion.Add(fileId);
                return;
            }

            string? storedName;
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = "SELECT StoredName FROM Files WHERE FileId = $fileId;";
                select.Parameters.AddWithValue("$fileId", fileId);
                storedName = await select.ExecuteScalarAsync(cancellationToken) as string;
            }
            if (storedName is null)
            {
                _pendingDeletion.Remove(fileId);
                return;
            }

            var path = Path.Combine(_storageDirectory, storedName);
            try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
            catch
            {
                _pendingDeletion.Add(fileId);
                return;
            }

            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM Files WHERE FileId = $fileId;";
            delete.Parameters.AddWithValue("$fileId", fileId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            _pendingDeletion.Remove(fileId);
        }

        private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
        {
            var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            return connection;
        }

        private static string CreateCode()
        {
            Span<char> code = stackalloc char[32];
            for (var index = 0; index < code.Length; index++)
                code[index] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
            return new string(code);
        }
    }
}

namespace FrostPeak.Relayer.Runtime
{
    using FrostPeak.Relayer.Configuration;

    internal static class AppMetadata
    {
        public const string ProductName = "FrostPeak Relayer";
        public const string Copyright = "© FrostPeak Studio";
        public const string RuntimeSummary = ".NET 10 · ASP.NET Core 10 · Microsoft.Data.Sqlite 10";
        public const string License = "GPL-3.0";

        public static string Architecture =>
            RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

        public static string Version => ResolveVersion();

#if RELAYER_CORE
        public static string ReleaseSummary => $"Core {Architecture} {Version} | {License}";
#else
        public static string ReleaseSummary => $"{Architecture} {Version} | {License}";
#endif

        public static string GetAboutText() => string.Join(
            Environment.NewLine,
            ProductName,
            ReleaseSummary,
            RuntimeSummary,
            Copyright);

        private static string ResolveVersion()
        {
            var raw = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (string.IsNullOrWhiteSpace(raw)) return "v26.1202";
            var plusIndex = raw.IndexOf('+');
            if (plusIndex >= 0) raw = raw[..plusIndex];
            return raw.StartsWith('v') ? raw : $"v{raw}";
        }
    }

    internal static class AutoStartManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string RunValueName = "FrostPeakRelayer";

        public static string? GetCurrentExecutablePath() =>
            NormalizeExecutablePath(Environment.ProcessPath);

        public static string? NormalizeExecutablePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                return Path.GetFullPath(path.Trim().Trim('"'));
            }
            catch
            {
                return null;
            }
        }

        public static string? ExtractRegisteredExecutablePath(string? command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            var trimmed = command.Trim();
            if (trimmed.StartsWith('"'))
            {
                var endQuote = trimmed.IndexOf('"', 1);
                return NormalizeExecutablePath(endQuote > 1 ? trimmed[1..endQuote] : trimmed);
            }

            if (File.Exists(trimmed) || trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return NormalizeExecutablePath(trimmed);

            var exeIndex = trimmed.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
            if (exeIndex >= 0)
                return NormalizeExecutablePath(trimmed[..(exeIndex + 4)]);

            var spaceIndex = trimmed.IndexOfAny([' ', '\t']);
            return NormalizeExecutablePath(spaceIndex > 0 ? trimmed[..spaceIndex] : trimmed);
        }

        public static bool IsDisabledInTaskManager()
        {
            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: false);
            return approvedKey?.GetValue(RunValueName) is byte[] state && state.Length > 0 && (state[0] & 1) != 0;
        }

        public static void SyncPathOnStartup()
        {
            if (IsDisabledInTaskManager())
            {
                DeleteEntries();
                return;
            }

            using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var registeredPath = ExtractRegisteredExecutablePath(runKey?.GetValue(RunValueName) as string);
            if (registeredPath is null)
                return;

            var currentPath = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(currentPath)
                || string.Equals(registeredPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!File.Exists(registeredPath))
                Apply(true);
        }

        public static void DeleteEntries()
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);

            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
            approvedKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }

        public static void Apply(bool enabled)
        {
            DeleteEntries();
            if (!enabled)
                return;

            var executable = GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(executable))
                throw new InvalidOperationException("Unable to determine current executable path.");

            using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            runKey.SetValue(RunValueName, $"\"{executable}\"");

            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupApprovedRunKeyPath, writable: true);
            approvedKey.SetValue(RunValueName, new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
        }

        public static bool IsEnabled()
        {
            if (IsDisabledInTaskManager())
            {
                DeleteEntries();
                return false;
            }

            using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var registeredPath = ExtractRegisteredExecutablePath(runKey?.GetValue(RunValueName) as string);
            if (registeredPath is null)
                return false;

            var currentPath = GetCurrentExecutablePath();
            if (!string.IsNullOrWhiteSpace(currentPath)
                && !string.Equals(registeredPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return File.Exists(registeredPath);
        }

        public static bool Toggle()
        {
            SyncPathOnStartup();
            var next = !IsEnabled();
            Apply(next);
            return next;
        }
    }

    internal static class RelaunchCoordinator
    {
        public const string RelaunchArgument = "--relaunch";
        private static readonly TimeSpan HandshakeAckTimeout = TimeSpan.FromSeconds(10);

        public static bool IsRelaunchArguments(string[] args, out int parentPid, out string readyEventName, out string ackEventName)
        {
            if (args.Length == 4
                && string.Equals(args[0], RelaunchArgument, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parentPid)
                && !string.IsNullOrWhiteSpace(args[2])
                && !string.IsNullOrWhiteSpace(args[3]))
            {
                readyEventName = args[2];
                ackEventName = args[3];
                return true;
            }

            parentPid = 0;
            readyEventName = string.Empty;
            ackEventName = string.Empty;
            return false;
        }

        public static async Task<bool> TryStartRelaunchHelperAsync(string executable)
        {
            const int maxAttempts = 3;
            var readyWaitTimeout = TimeSpan.FromSeconds(5);
            Process? helper = null;
            EventWaitHandle? readyEvent = null;
            EventWaitHandle? ackEvent = null;
            try
            {
                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    if (helper is null || helper.HasExited)
                    {
                        helper?.Dispose();
                        readyEvent?.Dispose();
                        ackEvent?.Dispose();
                        helper = null;
                        var readyName = $@"Local\FrostPeak.Relayer.RestartReady.{Guid.NewGuid():N}";
                        var ackName = $@"Local\FrostPeak.Relayer.RestartAck.{Guid.NewGuid():N}";
                        readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, readyName);
                        ackEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ackName);
                        try
                        {
                            helper = Process.Start(new ProcessStartInfo(executable)
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                ArgumentList =
                                {
                                    RelaunchArgument,
                                    Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                                    readyName,
                                    ackName
                                }
                            });
                        }
                        catch
                        {
                            helper = null;
                        }
                    }

                    if (helper is not null && readyEvent is not null && ackEvent is not null)
                    {
                        var currentHelper = helper;
                        var currentReady = readyEvent;
                        var readyReceived = await Task.Run(() =>
                        {
                            var deadline = Environment.TickCount64 + (long)readyWaitTimeout.TotalMilliseconds;
                            while (true)
                            {
                                if (currentReady.WaitOne(50)) return true;
                                if (currentHelper.HasExited || Environment.TickCount64 >= deadline) return false;
                            }
                        });
                        if (readyReceived && !helper.HasExited)
                        {
                            ackEvent.Set();
                            return true;
                        }
                    }
                }

                if (helper is not null && !helper.HasExited)
                {
                    try { helper.Kill(); } catch { }
                }
                return false;
            }
            finally
            {
                helper?.Dispose();
                readyEvent?.Dispose();
                ackEvent?.Dispose();
            }
        }

        public static bool WaitAndRelaunchParent(int parentPid, string readyEventName, string ackEventName)
        {
            Process? parentProcess = null;
            try
            {
                parentProcess = Process.GetProcessById(parentPid);
                using var readyEvent = EventWaitHandle.OpenExisting(readyEventName);
                using var ackEvent = EventWaitHandle.OpenExisting(ackEventName);
                readyEvent.Set();
                if (!ackEvent.WaitOne(HandshakeAckTimeout))
                    return true;

                try
                {
                    parentProcess.WaitForExit();
                }
                catch (InvalidOperationException)
                {
                }
            }
            catch
            {
                return true;
            }
            finally
            {
                parentProcess?.Dispose();
            }

            var executable = AutoStartManager.GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(executable))
                return false;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) Thread.Sleep(200);
                try
                {
                    using var started = Process.Start(new ProcessStartInfo(executable)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (started is not null)
                        return true;
                }
                catch
                {
                }
            }

            return false;
        }
    }

    internal enum ControlCommandResult
    {
        Succeeded,
        NotRunning,
        Failed
    }

    internal static class ControlIpc
    {
        public const string InstanceMutexName = @"Local\FrostPeak.Relayer.SingleInstance";

        private static string GetPipeName()
        {
            using var current = Process.GetCurrentProcess();
            return $"FrostPeak.Relayer.Control.{current.SessionId}";
        }

        public static bool IsInstanceRunning()
        {
            try
            {
                if (!Mutex.TryOpenExisting(InstanceMutexName, out var existing))
                    return false;
                existing.Dispose();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static ControlCommandResult SendCommand(string command)
        {
            if (!IsInstanceRunning())
                return ControlCommandResult.NotRunning;

            try
            {
                using var client = new NamedPipeClientStream(".", GetPipeName(), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
                client.Connect(3000);
                var utf8 = new UTF8Encoding(false);
                using var writer = new StreamWriter(client, utf8, 1024, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, utf8, false, 1024, leaveOpen: true);
                writer.WriteLine(command);
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var response = reader.ReadLineAsync(readCts.Token).GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(response) || !response.StartsWith("OK:", StringComparison.Ordinal))
                    return ControlCommandResult.Failed;

                if (int.TryParse(response.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                {
                    try
                    {
                        using var targetProcess = Process.GetProcessById(pid);
                        return targetProcess.WaitForExit(15000) ? ControlCommandResult.Succeeded : ControlCommandResult.Failed;
                    }
                    catch (ArgumentException)
                    {
                        return ControlCommandResult.Succeeded;
                    }
                    catch (InvalidOperationException)
                    {
                        return ControlCommandResult.Succeeded;
                    }
                }
                return ControlCommandResult.Succeeded;
            }
            catch
            {
                return IsInstanceRunning() ? ControlCommandResult.Failed : ControlCommandResult.NotRunning;
            }
        }

        public sealed class Server : IDisposable
        {
            private readonly Func<string, Task<bool>> _handler;
            private readonly CancellationTokenSource _cts = new();
            private readonly string _pipeName = GetPipeName();
            private readonly Task _loopTask;

            public Server(Func<string, Task<bool>> handler)
            {
                _handler = handler;
                _loopTask = Task.Run(ListenAsync);
            }

            private async Task ListenAsync()
            {
                var utf8 = new UTF8Encoding(false);
                while (!_cts.IsCancellationRequested)
                {
                    NamedPipeServerStream? server = null;
                    try
                    {
                        server = new NamedPipeServerStream(
                            _pipeName,
                            PipeDirection.InOut,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                        using var reader = new StreamReader(server, utf8, false, 1024, leaveOpen: true);
                        using var writer = new StreamWriter(server, utf8, 1024, leaveOpen: true) { AutoFlush = true };
                        var command = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                        var succeeded = !string.IsNullOrWhiteSpace(command)
                            && await _handler(command.Trim().ToUpperInvariant()).ConfigureAwait(false);
                        await writer.WriteLineAsync(succeeded ? $"OK:{Environment.ProcessId}" : "ERR").ConfigureAwait(false);
                        await writer.FlushAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                    }
                    finally
                    {
                        server?.Dispose();
                    }
                }
            }

            public void Dispose()
            {
                if (_cts.IsCancellationRequested) return;
                _cts.Cancel();
                try { _loopTask.Wait(500); } catch { }
                _cts.Dispose();
            }
        }
    }

    internal static class CliCommandRunner
    {
        private sealed class ConsoleAttachmentScope : IDisposable
        {
#if !RELAYER_CORE
            private readonly bool _attached;

            public ConsoleAttachmentScope(bool attached) => _attached = attached;
#endif

            public void Dispose()
            {
                try { Console.Out.Flush(); } catch { }
                try { Console.Error.Flush(); } catch { }
#if !RELAYER_CORE
                if (_attached)
                    try { FreeConsole(); } catch { }
#endif
            }
        }

#if !RELAYER_CORE
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr hFile);

        private const int AttachParentProcess = -1;
        private const int StdOutputHandle = -11;
        private const int StdErrorHandle = -12;
        private const uint FileTypeDisk = 0x0001;
        private const uint FileTypePipe = 0x0003;
#endif

        public static bool TryRun(string[] args, out int exitCode)
        {
            if (args.Length == 0
                || RelaunchCoordinator.IsRelaunchArguments(args, out _, out _, out _)
#if RELAYER_CORE
                || CoreHostRunner.IsDaemonArguments(args, out _)
#endif
                )
            {
                exitCode = 0;
                return false;
            }

            using var consoleScope = AttachConsoleForCli(out var padOutput, out var padError);
            if (args.Length != 1)
            {
                WriteCliLine(Console.Error, padError, "Invalid arguments. Run \"help\" to list available commands.");
                exitCode = 1;
                return true;
            }

            var command = args[0].Trim().ToLowerInvariant();
            switch (command)
            {
                case "help":
                case "--help":
                case "-h":
                    WriteCliLine(Console.Out, padOutput, GetHelpText());
                    exitCode = 0;
                    return true;
                case "config":
                    WriteCliLine(Console.Out, padOutput, GetDefaultConfigText());
                    exitCode = 0;
                    return true;
                case "startup":
                    try
                    {
                        WriteCliLine(Console.Out, padOutput, AutoStartManager.Toggle() ? "on" : "off");
                        exitCode = 0;
                    }
                    catch (Exception ex)
                    {
                        WriteCliLine(Console.Error, padError, ex.Message);
                        exitCode = 1;
                    }
                    return true;
                case "about":
                    WriteCliLine(Console.Out, padOutput, AppMetadata.GetAboutText());
                    exitCode = 0;
                    return true;
                case "restart":
                case "exit":
                {
                    var result = ControlIpc.SendCommand(command == "restart" ? "RESTART" : "EXIT");
                    if (result == ControlCommandResult.Succeeded)
                    {
                        exitCode = 0;
                        return true;
                    }
                    WriteCliLine(Console.Error, padError, result == ControlCommandResult.NotRunning ? "Not running" : "unsuccessful");
                    exitCode = 1;
                    return true;
                }
                default:
                    WriteCliLine(Console.Error, padError, $"Unknown command \"{args[0]}\". Run \"help\" to list available commands.");
                    exitCode = 1;
                    return true;
            }
        }

        private static void WriteCliLine(TextWriter writer, bool padForAttachedConsole, string text)
        {
            if (padForAttachedConsole)
            {
                var leadingLines = GetLeadingBlankLineCount();
                for (var index = 0; index < leadingLines; index++)
                    writer.WriteLine();
            }
            writer.WriteLine(text);
            if (padForAttachedConsole)
                writer.WriteLine();
        }

#if !RELAYER_CORE
        private static int GetLeadingBlankLineCount()
        {
            try
            {
                return Console.CursorLeft > 0 ? 2 : 1;
            }
            catch
            {
                return 2;
            }
        }

        private static bool IsRedirectedHandle(int stdHandle)
        {
            var handle = GetStdHandle(stdHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return false;
            var fileType = GetFileType(handle);
            return fileType is FileTypeDisk or FileTypePipe;
        }

        private static ConsoleAttachmentScope AttachConsoleForCli(out bool padOutput, out bool padError)
        {
            var utf8 = new UTF8Encoding(false);
            var outputRedirected = IsRedirectedHandle(StdOutputHandle);
            var errorRedirected = IsRedirectedHandle(StdErrorHandle);
            var attached = false;
            if ((!outputRedirected || !errorRedirected) && AttachConsole(AttachParentProcess))
            {
                attached = true;
                try { Console.OutputEncoding = utf8; } catch { }
                if (!outputRedirected)
                {
                    var stream = Console.OpenStandardOutput();
                    if (stream != Stream.Null)
                        Console.SetOut(new StreamWriter(stream, utf8) { AutoFlush = true });
                }
                if (!errorRedirected)
                {
                    var stream = Console.OpenStandardError();
                    if (stream != Stream.Null)
                        Console.SetError(new StreamWriter(stream, utf8) { AutoFlush = true });
                }
            }
            else
            {
                try { Console.OutputEncoding = utf8; } catch { }
            }
            padOutput = attached && !outputRedirected;
            padError = attached && !errorRedirected;
            return new ConsoleAttachmentScope(attached);
        }
#else
        private static int GetLeadingBlankLineCount() => 0;

        private static ConsoleAttachmentScope AttachConsoleForCli(out bool padOutput, out bool padError)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            padOutput = false;
            padError = false;
            return new ConsoleAttachmentScope();
        }
#endif

        private static string GetHelpText() => string.Join(
            Environment.NewLine,
            "You can use the following commands",
            "config - List the default configuration used when left blank",
            "startup - Toggle automatic startup",
            "about - View software information",
            "restart - Rerun the application; changes to `config.json` will only take effect after a restart.",
            "exit - Safely exit the program");

        private static string GetDefaultConfigText() => string.Join(
            Environment.NewLine,
            "!!! This is the default value when left blank; please refer to the actual configuration in `config.json`. !!!",
            "WebDisplayName: \"<b>FrostPeak</b> Relayer\"",
            "ClientIconData: \"(default icon)\"",
            "ClientIconMimeType: \"image/x-icon\"",
            "CustomDownloadAddress: \"\"",
            "ListenIp: \"0.0.0.0\"",
            "Port: \"48000\"",
            "StoragePath: \"/\"",
            "UseDeduplication: \"true\"",
            "MaxFileSizeMb: \"100\"",
            "MaxLifetimeHours: \"168\"",
            "AllowVisitorCustomLifetime: \"false\"",
            "PresetLifetimeHours: []",
            "AllowVisitorCustomDownloadCount: \"true\"",
            "MaxUploadSpeedMbps: \"0\"",
            "EnableChunkedUpload: \"true\"",
            "MaxConcurrentUploads: \"2\"",
            "MaxDownloadSpeedMbps: \"0\"",
            "MaxConcurrentDownloads: \"0\"",
            "IpRestrictionMode: \"disabled\"",
            "IpRestrictionEntries: \"\"",
            "EnableCustomCss: \"false\"",
            "CustomCss: \"<style></style>\"",
            "EnableCustomScript: \"false\"",
            "CustomScript: \"<script></script>\"");
    }

#if RELAYER_CORE
    internal static class CoreHostRunner
    {
        private const string DaemonArgument = "--daemon";
        private const uint DetachedProcess = 0x00000008;
        private const uint CreateNewProcessGroup = 0x00000200;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref StartupInfo lpStartupInfo,
            out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static bool IsDaemonArguments(string[] args, out string bootPipeName)
        {
            if (args.Length == 2
                && string.Equals(args[0], DaemonArgument, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(args[1]))
            {
                bootPipeName = args[1];
                return true;
            }
            bootPipeName = string.Empty;
            return false;
        }

        public static int LaunchDetachedDaemon() => LaunchDetachedDaemonAsync().GetAwaiter().GetResult();

        public static int RunDaemon(string bootPipeName) => RunDaemonAsync(bootPipeName).GetAwaiter().GetResult();

        private static async Task<int> LaunchDetachedDaemonAsync()
        {
            if (ControlIpc.IsInstanceRunning())
            {
                Console.Out.WriteLine("already running");
                return 1;
            }

            var executable = AutoStartManager.GetCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(executable))
            {
                Console.Error.WriteLine("Unable to determine current executable path.");
                return 1;
            }

            var bootPipeName = $"FrostPeak.Relayer.Boot.{Guid.NewGuid():N}";
            using var bootPipe = new NamedPipeServerStream(
                bootPipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var startupInfo = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
            var commandLine = new StringBuilder($"\"{executable}\" {DaemonArgument} {bootPipeName}");
            if (!CreateProcessW(
                executable,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                DetachedProcess | CreateNewProcessGroup,
                IntPtr.Zero,
                Environment.CurrentDirectory,
                ref startupInfo,
                out var processInfo))
            {
                Console.Error.WriteLine("Unable to start Relayer.");
                return 1;
            }

            Process? daemonProcess = null;
            try
            {
                CloseHandle(processInfo.hThread);
                CloseHandle(processInfo.hProcess);
                try { daemonProcess = Process.GetProcessById(processInfo.dwProcessId); } catch { }

                using var bootCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var connectTask = bootPipe.WaitForConnectionAsync(bootCts.Token);
                while (!connectTask.IsCompleted)
                {
                    if (daemonProcess is { HasExited: true })
                    {
                        await Task.WhenAny(connectTask, Task.Delay(200)).ConfigureAwait(false);
                        if (!connectTask.IsCompleted)
                            bootCts.Cancel();
                        break;
                    }
                    await Task.WhenAny(connectTask, Task.Delay(50, bootCts.Token)).ConfigureAwait(false);
                }

                await connectTask.ConfigureAwait(false);
                using var reader = new StreamReader(bootPipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                var response = await reader.ReadLineAsync(bootCts.Token).ConfigureAwait(false);
                if (string.Equals(response, "OK", StringComparison.Ordinal))
                    return 0;
                if (string.Equals(response, "DUP", StringComparison.Ordinal))
                {
                    Console.Out.WriteLine("already running");
                    return 1;
                }
                if (!string.IsNullOrEmpty(response) && response.StartsWith("ERR:", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine(response[4..]);
                    return 1;
                }
                Console.Error.WriteLine("Unable to start Relayer.");
                return 1;
            }
            catch
            {
                Console.Error.WriteLine("Unable to start Relayer.");
                return 1;
            }
            finally
            {
                daemonProcess?.Dispose();
            }
        }

        private static async Task<int> RunDaemonAsync(string bootPipeName)
        {
            using var instanceMutex = new Mutex(initiallyOwned: false, ControlIpc.InstanceMutexName);
            var ownsMutex = false;
            try
            {
                try
                {
                    ownsMutex = instanceMutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    ownsMutex = true;
                }

                if (!ownsMutex)
                {
                    SendBootStatus(bootPipeName, "DUP");
                    return 1;
                }

                Configuration.AppSettings settings;
                try
                {
                    settings = Configuration.AppSettings.LoadOrCreate(() => true).Settings;
                }
                catch (Exception ex)
                {
                    SendBootStatus(bootPipeName, $"ERR:Configuration: {ex.Message}");
                    return 1;
                }

                if (!Configuration.AppSettings.TryEnsureStorageAccessible(settings.StoragePath, out var storageError))
                {
                    SendBootStatus(bootPipeName, $"ERR:Storage directory is not writable: {storageError}");
                    return 1;
                }

                try
                {
                    AutoStartManager.SyncPathOnStartup();
                }
                catch
                {
                }

                var webHost = new Web.RelayerWebHost();
                try
                {
                    await webHost.StartAsync(settings).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    SendBootStatus(bootPipeName, $"ERR:Web service: {ex.Message}");
                    return 1;
                }

                var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var stateLock = new object();
                var isExiting = false;
                var isRestarting = false;

                using var controlServer = new ControlIpc.Server(async command =>
                {
                    if (string.Equals(command, "EXIT", StringComparison.Ordinal))
                    {
                        lock (stateLock)
                        {
                            if (isExiting || isRestarting) return false;
                            isExiting = true;
                        }
                        shutdownTcs.TrySetResult();
                        return true;
                    }

                    if (string.Equals(command, "RESTART", StringComparison.Ordinal))
                    {
                        lock (stateLock)
                        {
                            if (isExiting || isRestarting) return false;
                            isRestarting = true;
                        }

                        var executable = AutoStartManager.GetCurrentExecutablePath();
                        if (string.IsNullOrWhiteSpace(executable)
                            || !await RelaunchCoordinator.TryStartRelaunchHelperAsync(executable).ConfigureAwait(false))
                        {
                            lock (stateLock) { isRestarting = false; }
                            return false;
                        }

                        lock (stateLock) { isExiting = true; }
                        shutdownTcs.TrySetResult();
                        return true;
                    }

                    return false;
                });

                SendBootStatus(bootPipeName, "OK");
                await shutdownTcs.Task.ConfigureAwait(false);
                await webHost.StopAsync().ConfigureAwait(false);
                return 0;
            }
            finally
            {
                if (ownsMutex) instanceMutex.ReleaseMutex();
            }
        }

        private static void SendBootStatus(string bootPipeName, string status)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", bootPipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(5000);
                using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                writer.WriteLine(status);
                writer.Flush();
            }
            catch
            {
            }
        }
    }
#endif
}
