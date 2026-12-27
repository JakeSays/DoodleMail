// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The original of a reply or forward, as the formatted editor quotes it.
	/// </summary>
	/// <remarks>
	/// The markup is unchanged. The editor keeps the look of the original and removes scripts, tracking pictures and hidden
	/// content. A plain-text response uses the text of <see cref="MessageResponse"/> instead.
	/// </remarks>
	internal sealed class QuotedMessage
	{
		QuotedMessage (string html, string introduction, bool forwarded, EmbeddedPictures pictures, MessagePictures? shown)
		{
			Html = html;
			Introduction = introduction;
			IsForwarded = forwarded;
			Pictures = pictures;
			ShownPictures = shown;
		}

		/// <summary>
		/// Gets the markup to quote.
		/// </summary>
		/// <value>A complete document or a fragment, possibly with scripts and remote addresses.</value>
		internal string Html { get; }

		/// <summary>
		/// Gets the plain text above the original.
		/// </summary>
		/// <value>The attribution of a reply, or the headers of a forwarded message.</value>
		internal string Introduction { get; }

		/// <summary>
		/// Gets whether the original appears as forwarded content rather than as a block quote.
		/// </summary>
		/// <value>True for a forward, or false for a reply.</value>
		internal bool IsForwarded { get; }

		/// <summary>
		/// Gets the embedded pictures of the original, which become a part of the response.
		/// </summary>
		/// <value>The decoded pictures from the MIME parts around the body.</value>
		internal EmbeddedPictures Pictures { get; }

		/// <summary>
		/// Gets the pictures that the reader has already downloaded for the original.
		/// </summary>
		/// <remarks>
		/// The editor only displays them. The response still refers to their remote addresses.
		/// </remarks>
		/// <value>The pictures of the open message, or null if it has none.</value>
		internal MessagePictures? ShownPictures { get; }

		/// <summary>
		/// Prepares the original for the formatted editor.
		/// </summary>
		/// <param name="original">The original message, owned by the caller. The result does not refer to it.</param>
		/// <param name="kind">Reply or forwarding mode.</param>
		/// <param name="selection">The markup of the selected part to quote in a reply, or null for the whole body.</param>
		/// <param name="shown">The pictures of the message in the reader, or null.</param>
		/// <param name="cancellationToken">Cancels selecting the body and decoding its pictures.</param>
		/// <returns>The original, or null if the response contains it as an attachment.</returns>
		/// <exception cref="IOException">
		/// The body or one of its pictures could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The preparation was canceled.
		/// </exception>
		internal static QuotedMessage? Create (MimeMessage original, ResponseKind kind, string? selection, MessagePictures? shown, CancellationToken cancellationToken)
		{
			if (kind == ResponseKind.ForwardAttachment)
				return null;

			bool forwarded = kind == ResponseKind.Forward;
			var introduction = MessageResponse.Introduction (original, kind);
			var preview = new HtmlPreview (cancellationToken);
			var html = preview.Render (original, out bool plainText) ?? string.Empty;

			if (!forwarded && selection != null)
				html = selection;
			else if (plainText)
				html = "<!doctype html><body>" + html;

			return new QuotedMessage (html, introduction, forwarded, preview.Pictures, shown);
		}
	}
}
