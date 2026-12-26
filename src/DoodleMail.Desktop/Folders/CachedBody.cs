// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap.Offline;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects visible text for a page of cached messages without a server connection.
	/// Positions belong to the caller's page, never to an IMAP sequence.
	/// </summary>
	internal sealed class CachedBody
	{
		/// <summary>
		/// Gets the decoded, non-attachment text parts available for each position.
		/// </summary>
		internal List<(int Position, string Text)> Parts { get; } = [];

		/// <summary>
		/// Splits each part independently, leaving quoted reply lines out of semantic
		/// matching without changing the text used by literal body searches.
		/// </summary>
		internal IEnumerable<(int Position, string Text)> Passages (Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			foreach (var (position, text) in Parts) {
				foreach (var passage in split (WithoutQuotes (text, cancellationToken), cancellationToken))
					yield return (position, passage);
			}
		}

		/// <summary>
		/// Omits lines whose first non-whitespace character is a reply quote marker.
		/// </summary>
		static string WithoutQuotes (string text, CancellationToken cancellationToken)
		{
			if (!text.Contains ('>'))
				return text;

			var body = new StringBuilder ();

			foreach (var line in text.AsSpan ().EnumerateLines ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!line.TrimStart ().StartsWith (">"))
					body.Append (line).Append ('\n');
			}

			return body.ToString ();
		}

		/// <summary>
		/// Tests inline text in a borrowed original MIME stream. Excludes attachments and
		/// embedded messages, and never decrypts or resolves external resources.
		/// </summary>
		internal static bool Match (Stream stream, Func<string, bool> matches, CancellationToken cancellationToken)
		{
			using var message = MimeMessage.Load (stream, MimeContentStorage.Source, cancellationToken);
			using var parts = new MimeIterator (message);

			while (parts.MoveNext ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (parts.Current.IsAttachment || parts.Current is MessagePart)
					parts.SkipChildren ();
				else if (parts.Current is TextPart text && matches (FieldSearchQuery.BodyText (text)))
					return true;
			}

			return false;
		}

		/// <summary>
		/// Records a nonblank text part and returns false so the MIME walk continues to later parts.
		/// </summary>
		bool Collect (int position, string text)
		{
			if (!string.IsNullOrWhiteSpace (text))
				Parts.Add ((position, text));

			return false;
		}

		/// <summary>
		/// Identifies missing, unreadable or malformed cached content that can be skipped
		/// without excluding the message summary from the search.
		/// </summary>
		static bool Unavailable (Exception ex)
		{
			return ex is IOException or InvalidDataException or FormatException or MessageNotFoundException or UnauthorizedAccessException;
		}

		/// <summary>
		/// Reads the immutable archive file, not the folder UID. A missing file leaves
		/// its subject and preview eligible for ranking.
		/// </summary>
		internal void AddLocal (LocalStore store, int position, Guid emailId, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			try {
				using var stream = store.OpenMessage (emailId);

				Match (stream, text => Collect (position, text), cancellationToken);
			} catch (Exception ex) when (Unavailable (ex)) {
				Trace.TraceWarning ("Cannot read archived search body ({0}).", ex.GetType ().Name);
			}
		}

		/// <summary>
		/// Reads an offline membership's original or available text sections. The caller
		/// keeps the cache lease alive for the read, not for subsequent inference.
		/// </summary>
		internal async Task AddImapAsync (OfflineImapAccount cache, int position, Guid key, CancellationToken cancellationToken)
		{
			try {
				await ImapInbox.MatchCachedBodyAsync (cache, key, null, text => Collect (position, text), cancellationToken).ConfigureAwait (false);
			} catch (Exception ex) when (Unavailable (ex)) {
				Trace.TraceWarning ("Cannot read cached search body ({0}).", ex.GetType ().Name);
			}
		}
	}
}
