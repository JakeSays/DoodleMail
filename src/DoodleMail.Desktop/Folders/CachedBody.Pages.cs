// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	internal sealed partial class CachedBody
	{
		/// <summary>
		/// Reads a page from the borrowed archive or one IMAP cache lease, without fetching or changing flags.
		/// </summary>
		internal static async Task<CachedBody> ReadAsync (LocalStore archive, MailAccount? account, IReadOnlyDictionary<int, object> page, CancellationToken cancellationToken)
		{
			var bodies = new CachedBody ();

			if (account == null) {
				foreach (var (position, item) in page) {
					if (item is ArchiveRow row)
						bodies.AddLocal (archive, position, row.EmailId, cancellationToken);
				}
			} else {
				using var lease = SemanticIndexer.OpenCache (ImapInbox.DirectoryFor (account), account.Id, cancellationToken);

				foreach (var (position, item) in page) {
					if (item is InboxRow row)
						await bodies.AddImapAsync (lease.Account, position, row.Key, cancellationToken).ConfigureAwait (false);
				}
			}

			return bodies;
		}
	}
}
