// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Holds the bounded, untrusted text included in a single Scout chat.
	/// </summary>
	/// <param name="Messages">Body excerpts for a selected email or thread. Empty for mailbox searches.</param>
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
		/// Contains only the fields shared for one numbered search result.
		/// </summary>
		internal sealed record Source (string Text, string Subject, DateOnly? Sent, DateOnly? Received);

		/// <summary>
		/// Gets verified mailbox excerpts in relevance order, or null for a selected email or thread.
		/// </summary>
		internal Source[]? Sources { get; private init; }

		/// <summary>
		/// Maps each conversation excerpt to its position in the selected branch.
		/// These positions stay local and are valid only for that membership array.
		/// </summary>
		internal int[] ConversationPositions { get; private init; } = [];

		/// <summary>
		/// Gets whether the request is for a reply body rather than a chat answer.
		/// </summary>
		internal bool DraftingReply { get; init; }

		/// <summary>
		/// Gets the last completed suggestion for an explicit revision, never the composer's contents.
		/// </summary>
		internal string? PreviousSuggestion { get; init; }

		/// <summary>
		/// Bounds shared mail text without splitting a UTF-16 surrogate pair.
		/// </summary>
		internal static string Clip (string text, int limit)
		{
			if (text.Length <= limit)
				return text;

			return text[..(char.IsHighSurrogate (text[limit - 1]) ? limit - 1 : limit)];
		}

		/// <summary>
		/// Prepares up to five verified passages with their subjects and available calendar dates.
		/// </summary>
		/// <remarks>
		/// Count the subject and ISO dates against the mail text limit. Keep addresses, mailbox
		/// identifiers and other headers out of the chat request.
		/// </remarks>
		internal static ScoutMail FromSources (ScoutSource[] sources)
		{
			var excerpts = new Source[sources.Length];
			int remaining = MaxText, count = sources.Length;

			foreach (int i in Enumerable.Range (0, sources.Length).OrderBy (i => sources[i].Passage.Length)) {
				var source = sources[i];
				var subject = Clip (source.Hit.Subject, 160);
				DateOnly? received = source.Hit.Received is { } date ? DateOnly.FromDateTime (date.Date) : null;
				int metadata = subject.Length + (source.Sent.HasValue ? 10 : 0) + (received.HasValue ? 10 : 0);
				var text = Clip (source.Passage, remaining / count-- - metadata);

				excerpts[i] = new Source (text, subject, source.Sent, received);
				remaining -= text.Length + metadata;
			}

			return new ScoutMail ([], false, true) { Sources = excerpts };
		}

		/// <summary>
		/// Extracts the reader's visible body without print headers, links or image descriptions.
		/// </summary>
		internal static string BodyText (MessageContent message)
		{
			return ExtractText (message.BodyMarkup, message.IsPlainText, out _);
		}

		static string ExtractText (ReadOnlyMemory<char> body, bool plainText, out bool partial)
		{
			// Authored HTML is complete. Its style sheets and the data of its pictures must not use up the limit.
			var markup = plainText || body.IsEmpty ? body.ToString () : BodySanitizer.Sanitize (body.ToString ());
			var converter = new HtmlToText { OutputLinkUrls = false, OutputImageAltText = false };

			partial = markup.Length > MaxMarkup;

			return converter.Convert (partial ? markup[..MaxMarkup] : markup).Trim ();
		}

		/// <summary>
		/// Extracts the displayed email without resolving links or loading images.
		/// </summary>
		/// <returns>Null for encrypted, missing or non-text bodies.</returns>
		internal static ScoutMail? FromMessage (MessageContent message)
		{
			return FromBody (message.BodyMarkup, message.IsPlainText);
		}

		/// <summary>
		/// Bounds a reader body fragment captured before the reader could switch messages.
		/// </summary>
		/// <returns>Only the original email's text, or null if there is none to share.</returns>
		internal static ScoutMail? FromBody (ReadOnlyMemory<char> markup, bool plainText = false)
		{
			var text = ExtractText (markup, plainText, out bool partial);

			return text.Length == 0 ? null : new ScoutMail ([Clip (text, MaxText)], false, partial || text.Length > MaxText);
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
			var recent = Enumerable.Range (0, members.Length).OrderByDescending (i => ((IMessageListItem) members[i]).Received)
				.Take (MaxMessages).Reverse ();
			var bodies = new CachedBody ();
			bool partial = false;

			foreach (int position in recent) {
				cancellationToken.ThrowIfCancellationRequested ();

				try {
					using var stream = open (members[position]);
					var content = MessageContent.Read (stream, cancellationToken);

					if (content.BodyMarkup.IsEmpty)
						continue;

					var text = ExtractText (content.BodyMarkup, content.IsPlainText, out bool shortened);

					partial |= shortened;
					bodies.Parts.Add ((position, text));
				} catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or
					KeyNotFoundException or UnauthorizedAccessException) {
					System.Diagnostics.Trace.TraceWarning ("Cannot read cached Scout message ({0}).", ex.GetType ().Name);
				}
			}

			var replies = bodies.SplitReply (cancellationToken, keepInlineQuotes: true).Reply.Parts
				.Where (part => !string.IsNullOrWhiteSpace (part.Text)).ToArray ();
			var messages = replies.Select (part => part.Text.Trim ()).ToArray ();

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

			return new ScoutMail (messages, true, partial || messages.Length < members.Length) {
				ConversationPositions = replies.Select (part => part.Position).ToArray ()
			};
		}
	}
}
