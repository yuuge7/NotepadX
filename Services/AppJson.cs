using System.Text.Json.Serialization;

namespace NotepadX.Services;

// The serialisers are generated at build time. Working them out through reflection took a
// tenth of a second at every start.

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJson : JsonSerializerContext;

// A window that was never shown has no position, and NaN is not valid plain JSON.
[JsonSourceGenerationOptions(WriteIndented = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
[JsonSerializable(typeof(SessionState))]
internal sealed partial class SessionJson : JsonSerializerContext;
