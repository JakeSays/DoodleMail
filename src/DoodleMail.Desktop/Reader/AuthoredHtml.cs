// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using HyperText.Parsing;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The HTML body of a message as its sender encoded it.
	/// </summary>
	/// <remarks>
	/// The viewer needs the bytes, because the encoding can decide more than the letters: Hebrew text in ISO-8859-8 is stored
	/// in the order in which it appears on the screen.
	/// </remarks>
	/// <param name="Bytes">The body without its transfer encoding.</param>
	/// <param name="Charset">The encoding from the MIME header, or null if the header does not declare one.</param>
	internal sealed record AuthoredHtml (byte[] Bytes, string? Charset)
	{
		/// <summary>
		/// Copies the body from its MIME part.
		/// </summary>
		/// <param name="part">An HTML part, whose source must still be open.</param>
		/// <param name="cancellationToken">Cancels the copy.</param>
		/// <returns>The body, which does not refer to the part.</returns>
		/// <exception cref="IOException">
		/// The part could not be read.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The copy was canceled.
		/// </exception>
		internal static AuthoredHtml Read (TextPart part, CancellationToken cancellationToken)
		{
			using var bytes = new MemoryStream ();

			part.Content?.DecodeTo (bytes, cancellationToken);

			return new AuthoredHtml (bytes.ToArray (), part.ContentType.Charset);
		}

		/// <summary>
		/// Decodes the body with the same rules as the viewer.
		/// </summary>
		/// <returns>The unchanged HTML text of the sender.</returns>
		internal string Decode ()
		{
			return HtmlDecoder.Decode (Bytes, Charset).Text;
		}
	}
}
