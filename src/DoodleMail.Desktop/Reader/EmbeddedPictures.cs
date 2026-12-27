// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The decoded pictures that belong to the body of a message.
	/// </summary>
	/// <remarks>
	/// A body refers to them by Content-ID or Content-Location. They stay available after the MIME message is closed.
	/// </remarks>
	internal sealed class EmbeddedPictures
	{
		const string Scheme = "cid:";

		/// <summary>
		/// A sibling of the body and the identities under which the body can refer to it.
		/// </summary>
		/// <param name="ContentId">The Content-ID, or null if the part has none.</param>
		/// <param name="Location">The Content-Location as given in the part, or null if the part has none.</param>
		/// <param name="Address">The absolute address from the location and its base, or null if it cannot be determined.</param>
		/// <param name="Picture">The decoded picture, or null for a part of another type.</param>
		sealed record Entry (string? ContentId, Uri? Location, Uri? Address, ReaderImage? Picture);

		readonly List<Entry> entries;

		EmbeddedPictures (List<Entry> entries)
		{
			this.entries = entries;
		}

		/// <summary>
		/// Gets the collection for a message without embedded pictures.
		/// </summary>
		/// <value>A shared collection in which every lookup fails.</value>
		internal static EmbeddedPictures None { get; } = new EmbeddedPictures ([]);

		/// <summary>
		/// Checks whether the reader displays pictures of the given type.
		/// </summary>
		/// <param name="mimeType">The media type in lower case.</param>
		/// <returns>True for the raster formats that messages may contain.</returns>
		internal static bool IsSupported (string mimeType)
		{
			return mimeType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif";
		}

		/// <summary>
		/// Decodes all pictures in the multiparts around the body.
		/// </summary>
		/// <param name="groups">The related multiparts, starting with the innermost one. Its parts take precedence.</param>
		/// <param name="cancellationToken">Cancellation token checked for each part.</param>
		/// <returns>The decoded pictures, independent of the message.</returns>
		/// <exception cref="IOException">
		/// A part could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Decoding was canceled.
		/// </exception>
		internal static EmbeddedPictures Read (IEnumerable<MultipartRelated> groups, CancellationToken cancellationToken)
		{
			var entries = new List<Entry> ();

			foreach (var group in groups) {
				foreach (var entity in group) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (entity != group.Root)
						entries.Add (new Entry (entity.ContentId, entity.ContentLocation, FindAddress (group, entity), Decode (entity, cancellationToken)));
				}
			}

			return entries.Count == 0 ? None : new EmbeddedPictures (entries);
		}

		static Uri? FindAddress (MultipartRelated group, MimeEntity entity)
		{
			if (entity.ContentLocation is not { } location)
				return null;

			if (location.IsAbsoluteUri)
				return location;

			return (entity.ContentBase ?? group.ContentBase) is { } root && Uri.TryCreate (root, location, out var address) ? address : null;
		}

		static ReaderImage? Decode (MimeEntity entity, CancellationToken cancellationToken)
		{
			var type = entity.ContentType.MimeType.ToLowerInvariant ();

			if (entity is not MimePart { Content: { } content } || !IsSupported (type))
				return null;

			using var stream = new MemoryStream ();

			content.DecodeTo (stream, cancellationToken);
			return new ReaderImage (type, stream.ToArray ());
		}

		/// <summary>
		/// Finds the picture for a reference in the body.
		/// </summary>
		/// <param name="source">The reference exactly as in the markup, for example a <c>cid:</c> URL or a file name.</param>
		/// <returns>The picture, or null if the reference does not name an embedded picture.</returns>
		internal ReaderImage? Find (string source)
		{
			if (entries.Count == 0)
				return null;

			if (source.StartsWith (Scheme, StringComparison.OrdinalIgnoreCase)) {
				var id = source[Scheme.Length..];
				var decoded = Uri.UnescapeDataString (id);

				return entries.Find (entry => entry.ContentId != null && (entry.ContentId == id || entry.ContentId == decoded))?.Picture;
			}

			if (!Uri.TryCreate (source, UriKind.RelativeOrAbsolute, out var uri))
				return null;

			return entries.Find (entry => uri.IsAbsoluteUri ? entry.Address == uri : entry.Location == uri)?.Picture;
		}
	}
}
