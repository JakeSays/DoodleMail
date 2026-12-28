// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Holds the bounded, untrusted text included in a single Scout chat.
	/// </summary>
	/// <param name="Messages">Body excerpts in conversation or relevance order, without reader or message headers.</param>
	/// <param name="IsConversation">Whether the excerpts represent the selected thread rather than one email.</param>
	/// <param name="Partial">True if any messages were omitted or shortened.</param>
	internal sealed record ScoutMail (string[] Messages, bool IsConversation, bool Partial)
	{
		const int MaxMarkup = 256 * 1024;
		const int MaxMessages = 20;

		/// <summary>
		/// Limits the total email text included with one question.
		/// </summary>
		internal const int MaxText = 6000;

		/// <summary>
		/// Gets whether the messages are numbered search passages rather than a thread or email.
		/// </summary>
		internal bool IsSearch { get; init; }

		static string Clip (string text, int limit)
		{
			if (text.Length <= limit)
				return text;

			return text[..(char.IsHighSurrogate (text[limit - 1]) ? limit - 1 : limit)];
		}

		/// <summary>
		/// Extracts the reader's visible body without print headers, links or image descriptions.
		/// </summary>
		internal static string BodyText (MessageContent message)
		{
			var markup = message.BodyMarkup;
			var converter = new HtmlToText { OutputLinkUrls = false, OutputImageAltText = false };

			return converter.Convert (markup[..Math.Min (markup.Length, MaxMarkup)].ToString ()).Trim ();
		}

		/// <summary>
		/// Extracts the displayed email without resolving links or loading images.
		/// </summary>
		/// <returns>Null for encrypted, missing or non-text bodies.</returns>
		internal static ScoutMail? FromMessage (MessageContent message)
		{
			var text = BodyText (message);

			return text.Length == 0 ? null : new ScoutMail ([Clip (text, MaxText)], false,
				message.BodyMarkup.Length > MaxMarkup || text.Length > MaxText);
		}

		/// <summary>
		/// Reads the selected branch's most recent cached originals, including folded replies.
		/// </summary>
		/// <remarks>
		/// The caller supplies a cache-only opener. Each stream is disposed before moving on.
		/// Missing bodies never trigger a download, and no message is marked read.
		/// Inline replies retain first-level quotes when they fit in the message's share
		/// of the text budget. The author's own words take priority over quoted text.
		/// </remarks>
		/// <returns>New contributions in receipt order, or null if none are readable.</returns>
		internal static ScoutMail? FromConversation (IFolderEntry[] members, Func<IFolderEntry, Stream> open, CancellationToken cancellationToken)
		{
			var recent = members.OrderByDescending (row => ((IMessageListItem) row).Received).Take (MaxMessages).Reverse ();
			var bodies = new CachedBody ();
			bool partial = false;

			foreach (var member in recent) {
				cancellationToken.ThrowIfCancellationRequested ();

				try {
					using var stream = open (member);
					var content = MessageContent.Read (stream, cancellationToken);

					if (content.BodyMarkup.IsEmpty)
						continue;

					partial |= content.BodyMarkup.Length > MaxMarkup;
					bodies.Parts.Add ((bodies.Parts.Count, BodyText (content)));
				} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or
					KeyNotFoundException or UnauthorizedAccessException) {
					System.Diagnostics.Trace.TraceWarning ("Cannot read cached Scout message ({0}).", ex.GetType ().Name);
				}
			}

			var replies = bodies.SplitReply (cancellationToken, keepInlineQuotes: true).Reply.Parts;
			var messages = replies.Select (part => part.Text.Trim ()).Where (text => text.Length > 0).ToArray ();

			if (messages.Length == 0)
				return null;

			// Allocate short replies first so a long early message cannot crowd out later decisions.
			int remaining = MaxText, count = messages.Length;

			foreach (int index in Enumerable.Range (0, messages.Length).OrderBy (i => messages[i].Length)) {
				int limit = remaining / count--;

				if (messages[index].Length > limit) {
					var text = CachedBody.WithoutQuotes (messages[index], cancellationToken).Trim ();

					messages[index] = Clip (text, limit);
					partial = true;
				}

				remaining -= messages[index].Length;
			}

			return new ScoutMail (messages, true, partial || messages.Length < members.Length);
		}
	}
}
