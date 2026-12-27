// SPDX-License-Identifier: GPL-3.0-only

using Std.Html.Controls.Resources;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Supplies an <see cref="HtmlEditor"/> with the pictures of a draft or signature.
	/// </summary>
	/// <remarks>
	/// Only pictures in memory are available. Every other request, such as one for a remote image, stays blocked.
	/// </remarks>
	internal sealed class ComposerPictureProvider : ResourceProvider
	{
		const string Scheme = "cid:";

		readonly Dictionary<string, ComposerPicture> pictures = new Dictionary<string, ComposerPicture> (StringComparer.OrdinalIgnoreCase);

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
		/// Finds the picture for a <c>cid:</c> URL.
		/// </summary>
		/// <param name="address">The source of an image element.</param>
		/// <returns>The picture, or null if the address has another scheme or names an unknown picture.</returns>
		internal ComposerPicture? Find (string address)
		{
			return address.StartsWith (Scheme, StringComparison.OrdinalIgnoreCase) ?
				pictures.GetValueOrDefault (Uri.UnescapeDataString (address[Scheme.Length..])) : null;
		}

		/// <summary>
		/// Releases all pictures.
		/// </summary>
		internal void Clear ()
		{
			pictures.Clear ();
		}

		/// <summary>
		/// Loads a picture from memory for the editor.
		/// </summary>
		/// <param name="request">The file the document refers to.</param>
		/// <param name="cancellationToken">Not used, because the picture is available at once.</param>
		/// <returns>A completed task yielding the picture, or null for anything else.</returns>
		public override Task<ResourceContent?> Load (ResourceRequest request, CancellationToken cancellationToken)
		{
			return Task.FromResult (Find (request.Text) is { } picture ? new ResourceContent (picture.Bytes) : null);
		}
	}
}
