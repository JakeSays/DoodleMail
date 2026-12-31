// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using HyperText.Layout.Loading;
using HyperText.Painting.Loading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Supplies an <see cref="HtmlEditor"/> with the pictures of a draft, a signature or a quoted message.
	/// </summary>
	/// <remarks>
	/// Only pictures in memory are available. A remote image that the reader has not downloaded stays blocked, and the editor
	/// shows a placeholder for it.
	/// </remarks>
	internal sealed class ComposerPictureProvider : ResourceProvider
	{
		const string Scheme = "cid:";

		readonly Dictionary<string, ComposerPicture> pictures = new Dictionary<string, ComposerPicture> (StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<ReaderImage, ComposerPicture?> quoted = [];
		QuotedMessage? original;

		/// <summary>
		/// Makes pictures available under their <see cref="ComposerPicture.ContentId"/>.
		/// </summary>
		/// <param name="supplied">The pictures to add, or null for none.</param>
		internal void Add (IEnumerable<ComposerPicture>? supplied)
		{
			foreach (var picture in supplied ?? [])
				pictures[picture.ContentId] = picture;
		}

		/// <summary>
		/// Makes the pictures of a quoted message available under the addresses in its markup.
		/// </summary>
		/// <param name="message">The original of the response.</param>
		internal void AddOriginal (QuotedMessage message)
		{
			original = message;
		}

		/// <summary>
		/// Finds a picture that belongs into the message.
		/// </summary>
		/// <remarks>
		/// An embedded picture of the original gets an identity of its own the first time, and keeps it.
		/// </remarks>
		/// <param name="address">The <c>cid:</c> URL, or another address under which the original refers to an embedded picture.</param>
		/// <returns>The picture, or null for a remote or unknown one.</returns>
		internal ComposerPicture? Find (string address)
		{
			if (address.StartsWith (Scheme, StringComparison.OrdinalIgnoreCase) &&
				pictures.GetValueOrDefault (Uri.UnescapeDataString (address[Scheme.Length..])) is { } known)
				return known;

			if (original?.Pictures.Find (address) is not { } image)
				return null;

			if (!quoted.TryGetValue (image, out var picture))
				quoted[image] = picture = Convert (image);

			return picture;
		}

		/// <summary>
		/// Releases all pictures.
		/// </summary>
		internal void Clear ()
		{
			pictures.Clear ();
			quoted.Clear ();
			original = null;
		}

		/// <summary>
		/// Copies an embedded picture, converting formats that mail readers may not show to PNG.
		/// </summary>
		static ComposerPicture? Convert (ReaderImage image)
		{
			using var source = new MemoryStream (image.Bytes, false);

			try {
				return image.MimeType is "image/png" or "image/jpeg" or "image/gif" ? ComposerPicture.Read (Guid.NewGuid (), source, null) :
					PictureConverter.ConvertBitmap (source, null);
			} catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException) {
				// The file is damaged, too large, or not a picture.
				return null;
			}
		}

		/// <summary>
		/// Loads a picture from memory for the editor.
		/// </summary>
		/// <param name="request">The file the document refers to.</param>
		/// <param name="cancellationToken">Not used, because the picture is available at once.</param>
		/// <returns>A completed task yielding the picture, a placeholder for a remote one, or null for anything else.</returns>
		public override Task<ResourceContent?> Load (ResourceRequest request, CancellationToken cancellationToken)
		{
			var bytes = Find (request.Uri)?.Bytes;

			// The reader has already downloaded this one, so the quote can look the same.
			if (bytes == null && request.Kind == ResourceKind.Image)
				bytes = original?.ShownPictures?.Find (request.ResolvedUri)?.Bytes;

			if (bytes != null)
				return Task.FromResult<ResourceContent?> (new ResourceContent (bytes));

			bool remote = Uri.TryCreate (request.ResolvedUri, UriKind.Absolute, out var uri) && RemoteImageDownload.IsEligible (uri);

			return Task.FromResult (remote ? ResourceContent.NotDownloaded : null);
		}
	}
}
