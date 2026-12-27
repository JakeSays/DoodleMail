// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DoodleMail.Agents {
	/// <summary>
	/// Frames a single outstanding tool request and its response on a current-user pipe.
	/// </summary>
	internal static class AgentPipe
	{
		/// <summary>
		/// Maximum encoded request size, excluding the frame header.
		/// </summary>
		internal const int RequestLimit = 16 * 1024;

		/// <summary>
		/// Maximum encoded response size, excluding the frame header.
		/// </summary>
		internal const int ResponseLimit = 4 * 1024 * 1024;

		/// <summary>
		/// Gets the versioned endpoint. Named pipes use Unix domain sockets on Linux.
		/// </summary>
		internal static string Name => OperatingSystem.IsWindows () ? "DoodleMail.Mcp.v1." + Environment.UserName :
			Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "mcp-v1.sock");

		/// <summary>
		/// Reads one bounded UTF-8 JSON object without taking ownership of the connection.
		/// </summary>
		internal static async Task<JsonObject> ReadAsync (Stream pipe, int maximum, CancellationToken cancellationToken)
		{
			var header = new byte[4];

			await pipe.ReadExactlyAsync (header, cancellationToken).ConfigureAwait (false);
			int length = BinaryPrimitives.ReadInt32LittleEndian (header);

			if (length <= 0 || length > maximum)
				throw new InvalidDataException ("Invalid agent frame length.");

			var buffer = new byte[length];

			await pipe.ReadExactlyAsync (buffer, cancellationToken).ConfigureAwait (false);

			return JsonNode.Parse (buffer, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 }) as JsonObject
				?? throw new InvalidDataException ("Expected an agent request or response.");
		}

		/// <summary>
		/// Writes one complete frame. The caller closes the connection after any interrupted write.
		/// </summary>
		internal static async Task WriteAsync (Stream pipe, JsonObject value, int maximum, CancellationToken cancellationToken)
		{
			using var frame = new MemoryStream ();

			frame.Position = 4;

			using (var writer = new Utf8JsonWriter (frame))
				value.WriteTo (writer);

			int length = checked ((int) frame.Length);

			if (length - 4 > maximum)
				throw new InvalidDataException ("Agent frame too large.");

			BinaryPrimitives.WriteInt32LittleEndian (frame.GetBuffer (), length - 4);

			await pipe.WriteAsync (frame.GetBuffer ().AsMemory (0, length), cancellationToken).ConfigureAwait (false);
		}
	}
}
