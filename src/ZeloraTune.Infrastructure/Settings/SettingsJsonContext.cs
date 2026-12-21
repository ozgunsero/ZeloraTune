// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.Infrastructure.Settings;

/// <summary>
/// Source-generated (reflection-free, trimming/AOT-safe) serializer metadata for the settings file.
/// Enums are written as names so the file stays human-editable and stable across enum reordering.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    AllowTrailingCommas = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(GeneralSettings))]
[JsonSerializable(typeof(JunkCleanerSettings))]
[JsonSerializable(typeof(DuplicateFinderSettings))]
[JsonSerializable(typeof(StorageSettings))]
[JsonSerializable(typeof(BoosterSettings))]
[JsonSerializable(typeof(ExclusionSettings))]
[JsonSerializable(typeof(SafetySettings))]
[JsonSerializable(typeof(AutomationSettings))]
[JsonSerializable(typeof(SmartCleanupSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
