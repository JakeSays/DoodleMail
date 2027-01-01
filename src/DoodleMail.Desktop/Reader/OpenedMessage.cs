// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace DoodleMail.Desktop {
	/// <summary>
	/// A message that the reader has opened, with everything that its card displays.
	/// </summary>
	/// <remarks>
	/// In a conversation, several messages can be open at the same time. Each one keeps its own body, attachments and source.
	/// </remarks>
	internal sealed class OpenedMessage
	{
		/// <summary>
		/// Combines the prepared message with its original.
		/// </summary>
		/// <param name="content">The prepared headers, body and attachment list.</param>
		/// <param name="source">Opens the original message.</param>
		/// <param name="unlocked">Whether the user has decrypted the message.</param>
		/// <param name="attachmentMessage">The decrypted message for saving its attachments, or null if none is needed.</param>
		internal OpenedMessage (MessageContent content, Func<Task<Stream>> source, bool unlocked, byte[]? attachmentMessage)
		{
			Content = content;
			Source = source;
			Signature = ReaderSignature.Banner (content.Signatures);
			Encryption = unlocked ? "Encrypted to you with OpenPGP" : content.IsLocked ? "Encrypted with OpenPGP" : null;

			if (content.InlineEncryption)
				Encryption = unlocked ? "Inline OpenPGP text decrypted. Attachments are outside the encrypted block." : "Encrypted inline OpenPGP text";

			if (!unlocked || content.InlineEncryption)
				AttachmentSource = source;
			else if (attachmentMessage != null)
				AttachmentSource = () => Task.FromResult<Stream> (new MemoryStream (attachmentMessage, false));
		}

		/// <summary>
		/// Gets the prepared message.
		/// </summary>
		/// <value>The content from which the body was created. Printing uses it as well.</value>
		internal MessageContent Content { get; }

		/// <summary>
		/// Gets the factory for the original bytes, which stay encrypted for an encrypted message.
		/// </summary>
		/// <value>Each returned stream belongs to the caller.</value>
		internal Func<Task<Stream>> Source { get; }

		/// <summary>
		/// Gets the factory for the message that contains the attachments.
		/// </summary>
		/// <value>The original or its decrypted copy, or null if there is nothing to save.</value>
		internal Func<Task<Stream>>? AttachmentSource { get; }

		/// <summary>
		/// Gets the most important signature finding for the notice in the card.
		/// </summary>
		/// <value>The finding, or null for a message without a signature.</value>
		internal SignatureFinding? Signature { get; }

		/// <summary>
		/// Gets the text of the encryption notice.
		/// </summary>
		/// <value>The text, or null for a message that is not encrypted.</value>
		internal string? Encryption { get; }

		/// <summary>
		/// Gets or sets the sender checks for the details dialog, which can still be running.
		/// </summary>
		/// <value>The findings, or null if the checks were interrupted or the original is not cached.</value>
		internal Task<MessageAuthentication?> Authentication { get; set; } = Task.FromResult<MessageAuthentication?> (null);

		/// <summary>
		/// Gets or sets the view with the rendered body.
		/// </summary>
		/// <value>The loaded view, or null if the message is locked or could not be displayed.</value>
		internal MessageBodyView? Body { get; set; }

		/// <summary>
		/// Gets or sets the text that replaces a missing body.
		/// </summary>
		/// <value>The request to unlock the message or an error, otherwise an empty string.</value>
		internal string Notice { get; set; } = string.Empty;

		/// <summary>
		/// Releases the rendered body.
		/// </summary>
		internal void Close ()
		{
			Body?.Close ();
		}
	}
}
