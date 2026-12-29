// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Supplies compile-time metadata for reading Codex profiles without reflection.
	/// </summary>
	[TomlSerializable (typeof (TomlTable))]
	internal partial class AgentTomlContext : TomlSerializerContext
	{
	}

	/// <summary>
	/// The edits available for a snapshot of an assistant's user configuration.
	/// </summary>
	/// <remarks>
	/// Only a plain Doodle Mail launch entry can be removed or repaired. A custom entry, an
	/// alias or a name collision is left to the assistant. Never serialize the entire profile:
	/// unrelated settings, comments and formatting belong to the user.
	/// </remarks>
	internal sealed class AgentRegistration
	{
		const string Name = "doodlemail";
		static readonly UTF8Encoding Utf8 = new UTF8Encoding (false, true);
		readonly string path;
		readonly string bridge;
		readonly byte[]? original;
		string? connect;
		string? remove;

		/// <summary>
		/// Gets whether the profile already launches this installation's bridge.
		/// </summary>
		internal bool Configured { get; private set; }

		/// <summary>
		/// Gets whether a new entry can be added or a stale path replaced.
		/// </summary>
		internal bool CanConnect => connect != null;

		/// <summary>
		/// Gets whether the existing entry can be removed without losing custom options.
		/// </summary>
		internal bool CanRemove => remove != null;

		/// <summary>
		/// Reads a per-user profile without creating it or changing access permissions.
		/// </summary>
		internal AgentRegistration (string path, string bridge) : this (path, bridge, ReadProfile (path))
		{
		}

		AgentRegistration (string path, string bridge, byte[]? bytes)
		{
			if (!Path.IsPathFullyQualified (bridge))
				throw new InvalidDataException ("Automatic setup requires an absolute command path.");

			this.path = path;
			this.bridge = bridge;
			original = bytes;
			Inspect (bytes);
		}

		static byte[]? ReadProfile (string path)
		{
			if (!Path.IsPathFullyQualified (path))
				throw new InvalidDataException ("Automatic setup requires an absolute profile path.");
			if (new FileInfo (path).LinkTarget != null)
				throw new IOException ("This profile is a link. Manage it in the assistant instead.");

			try {
				return File.ReadAllBytes (path);
			} catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
				return null;
			}
		}

		void Inspect (byte[]? bytes)
		{
			try {
				var text = bytes == null ? "" : Utf8.GetString (bytes.AsSpan ().StartsWith (Encoding.UTF8.Preamble) ? bytes.AsSpan (3) : bytes);

				if (path.EndsWith (".toml", StringComparison.Ordinal))
					InspectToml (text);
				else
					InspectJson (bytes == null ? "{}" : text);
			} catch (Exception ex) when (ex is JsonException or TomlException or DecoderFallbackException or InvalidOperationException) {
				// Parser diagnostics can contain private profile values.
				throw new InvalidDataException ("Cannot read the assistant's configuration. Check it in the app before trying again.", ex);
			}
		}

		bool IsBridge ([NotNullWhen (true)] string? command)
		{
			return command != null && Path.IsPathFullyQualified (command) &&
				string.Equals (Path.GetFileName (command), Path.GetFileName (bridge), PathComparison);
		}

		static StringComparison PathComparison => OperatingSystem.IsWindows () ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		static string TomlEntry (string command, string newline)
		{
			var escaped = command.Replace ("\\", "\\\\").Replace ("\"", "\\\"");

			return $"[mcp_servers.{Name}]{newline}command = \"{escaped}\"{newline}";
		}

		void InspectToml (string text)
		{
			var root = TomlSerializer.Deserialize (text, AgentTomlContext.Default.TomlTable);
			var newline = text.Contains ("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
			var entry = TomlEntry (bridge, newline);

			if (root != null && root.TryGetValue ("mcp_servers", out var value)) {
				if (value is not TomlTable servers)
					throw new InvalidDataException ("Expected an mcp_servers table.");

				foreach (var pair in servers) {
					string? command = pair.Value is TomlTable server && server.TryGetValue ("command", out var field) ? field as string : null;

					if (!IsBridge (command)) {
						if (pair.Key.Equals (Name, StringComparison.OrdinalIgnoreCase))
							return;
						continue;
					}

					Configured = bridge.Equals (command, PathComparison);
					if (pair.Key != Name || pair.Value is not TomlTable { Count: 1 })
						return;

					var old = TomlEntry (command, newline);
					int start = text.IndexOf (old, StringComparison.Ordinal);

					if (start < 0 || start != text.LastIndexOf (old, StringComparison.Ordinal))
						return;

					remove = text.Remove (start, old.Length);

					if (!Configured)
						connect = remove.Insert (start, entry);

					return;
				}
			}

			connect = text + (text.Length > 0 && !text.EndsWith ('\n') ? newline : "") + entry;
		}

		string JsonEntry (string command)
		{
			var type = Path.GetFileName (path) switch {
				"mcp-config.json" => "\"type\":\"local\",",
				".claude.json" => "\"type\":\"stdio\",",
				_ => ""
			};

			return $"{{{type}\"command\":\"{JsonEncodedText.Encode (command)}\",\"args\":[]}}";
		}

		void InspectJson (string text)
		{
			bool jsonc = Path.GetFileName (path) == "mcp-config.json";
			var options = new JsonDocumentOptions {
				AllowDuplicateProperties = false, AllowTrailingCommas = jsonc,
				CommentHandling = jsonc ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow
			};
			var bytes = Utf8.GetBytes (text);
			using var document = JsonDocument.Parse (bytes, options);
			var root = document.RootElement;
			var entry = $"\"{Name}\": {JsonEntry (bridge)}";

			if (root.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException ("Expected a JSON object.");

			if (!root.TryGetProperty ("mcpServers", out var servers)) {
				connect = InsertFirst (bytes, false, $"\"mcpServers\": {{{entry}}}", root.GetPropertyCount () > 0);
				return;
			}

			if (servers.ValueKind != JsonValueKind.Object)
				throw new InvalidDataException ("Expected an mcpServers object.");

			foreach (var pair in servers.EnumerateObject ()) {
				var command = pair.Value.ValueKind == JsonValueKind.Object && pair.Value.TryGetProperty ("command", out var field) &&
					field.ValueKind == JsonValueKind.String ? field.GetString () : null;

				if (!IsBridge (command)) {
					if (pair.Name.Equals (Name, StringComparison.OrdinalIgnoreCase))
						return;

					continue;
				}

				Configured = bridge.Equals (command, PathComparison);
				using var expected = JsonDocument.Parse (JsonEntry (command));

				if (pair.Name != Name || !JsonElement.DeepEquals (pair.Value, expected.RootElement))
					return;

				EditJsonEntry (bytes);
				return;
			}

			connect = InsertFirst (bytes, true, entry, servers.GetPropertyCount () > 0);
		}

		static Utf8JsonReader StartObject (byte[] bytes, bool servers)
		{
			var reader = new Utf8JsonReader (bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

			reader.Read ();

			if (servers) {
				while (reader.Read () && !reader.ValueTextEquals ("mcpServers"u8))
					reader.Skip ();

				reader.Read ();
			}

			return reader;
		}

		static string InsertFirst (byte[] bytes, bool servers, string entry, bool hasItems)
		{
			var reader = StartObject (bytes, servers);
			int offset = (int) reader.BytesConsumed;

			return Utf8.GetString (bytes, 0, offset) + entry + (hasItems ? "," : "") + Utf8.GetString (bytes.AsSpan (offset));
		}

		void EditJsonEntry (byte[] bytes)
		{
			var reader = StartObject (bytes, true);
			int previous = -1;

			while (reader.Read () && reader.TokenType == JsonTokenType.PropertyName) {
				if (!reader.ValueTextEquals (Name)) {
					reader.Skip ();
					previous = (int) reader.BytesConsumed;
					continue;
				}

				int start = (int) reader.TokenStartIndex;
				reader.Read ();

				int value = (int) reader.TokenStartIndex;
				reader.Skip ();

				int end = (int) reader.BytesConsumed;

				if (!Configured)
					connect = Utf8.GetString (bytes, 0, value) + JsonEntry (bridge) + Utf8.GetString (bytes.AsSpan (end));

				// Remove just the separator, not comments attached to a neighboring server.
				var before = Utf8.GetString (bytes, 0, start);
				var after = Utf8.GetString (bytes.AsSpan (end));

				if (after.AsSpan ().TrimStart ().StartsWith (",")) {
					after = after.Remove (after.IndexOf (','), 1);
				} else if (previous >= 0) {
					int offset = Utf8.GetCharCount (bytes, 0, previous);
					if (!before.AsSpan (offset).TrimStart ().StartsWith (","))
						return;

					before = before.Remove (before.IndexOf (',', offset), 1);
				}

				remove = before + after;
				return;
			}
		}

		/// <summary>
		/// Applies the confirmed edit only if the inspected profile is still current.
		/// </summary>
		/// <remarks>
		/// Reparse before replacing the file. A private temporary file in the same directory keeps
		/// other profile data out of shared temporary storage and avoids partial writes.
		/// </remarks>
		internal void Save (bool disconnect)
		{
			var updated = disconnect ? remove : connect;

			if (updated == null)
				throw new InvalidOperationException ("This registration cannot be changed automatically.");

			if (!disconnect && !File.Exists (bridge))
				throw new FileNotFoundException ("The Doodle Mail bridge is missing. Reinstall Doodle Mail.");

			var bytes = Utf8.GetBytes (updated);

			if (original != null && original.AsSpan ().StartsWith (Encoding.UTF8.Preamble))
				bytes = [.. Encoding.UTF8.Preamble, .. bytes];

			var proposed = new AgentRegistration (path, bridge, bytes);

			if (disconnect ? !proposed.CanConnect || proposed.CanRemove : !proposed.Configured || !proposed.CanRemove)
				throw new InvalidDataException ("Cannot safely update this profile. Manage it in the assistant instead.");

			var directory = Path.GetDirectoryName (path)!;
			var temporary = Path.Combine (directory, Path.GetRandomFileName ());
			var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };

			if (!OperatingSystem.IsWindows ())
				options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

			Directory.CreateDirectory (directory);

			var stream = new FileStream (temporary, options);

			try {
				using (stream)
					stream.Write (bytes);

				if (original == null) {
					File.Move (temporary, path);
				} else {
					if (ReadProfile (path) is not { } current || !current.AsSpan ().SequenceEqual (original))
						throw new IOException ("The assistant's settings changed. Refresh and try again.");

					File.Replace (temporary, path, null);
				}
			} finally {
				File.Delete (temporary);
			}
		}
	}
}
