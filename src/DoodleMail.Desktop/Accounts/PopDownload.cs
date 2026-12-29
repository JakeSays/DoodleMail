// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Collects committed changes from one POP3 maildrop, including partial progress after interruption.
	/// </summary>
	internal sealed class PopDownload
	{
		readonly HashSet<long> folders = [];
		readonly LocalStore archive;

		/// <summary>
		/// Starts a retrieval into the caller-owned archive.
		/// </summary>
		internal PopDownload (LocalStore archive)
		{
			this.archive = archive;
		}

		/// <summary>
		/// Gets the distinct local folders changed by committed deliveries.
		/// </summary>
		internal IReadOnlySet<long> Folders => folders;

		/// <summary>
		/// Gets whether any committed delivery allows a new-mail alert.
		/// </summary>
		internal bool Notify { get; private set; }

		/// <summary>
		/// Gets the first filtering problem that caused fallback to Inbox.
		/// </summary>
		internal string? FilteringError { get; private set; }

		/// <summary>
		/// Gets whether every message in this maildrop snapshot was accounted for.
		/// </summary>
		internal bool Complete { get; private set; }

		/// <summary>
		/// Downloads unrecorded UIDLs in server order using the same rules for manual and scheduled retrieval.
		/// </summary>
		/// <remarks>
		/// The caller owns the POP3 session. Each returned stream belongs to this method.
		/// A failure after a commit cannot cause the same message to be filed again on retry.
		/// </remarks>
		/// <param name="book">The cached identities and contacts for filtering.</param>
		/// <param name="account">The authenticated POP3 profile.</param>
		/// <param name="count">The server's message count.</param>
		/// <param name="ids">The complete UIDL snapshot in message-index order.</param>
		/// <param name="retrieve">Reads a message by zero-based index in this session only.</param>
		/// <param name="delivered">Observes each newly committed primary membership once.</param>
		/// <param name="cancellationToken">Cancels further downloads without reverting earlier deliveries.</param>
		internal async Task RunAsync (AccountBook book, MailAccount account, int count, IList<string> ids,
			Func<int, CancellationToken, Task<Stream>> retrieve, Action<LocalStore, ArchiveRow> delivered, CancellationToken cancellationToken)
		{
			if (ids.Count != count || ids.Any (string.IsNullOrEmpty) || ids.Distinct (StringComparer.Ordinal).Count () != ids.Count)
				throw new InvalidOperationException ("Cannot download reliably: the POP3 server did not supply distinct message IDs.");

			var known = archive.GetPopReceipts (account.Id);
			RuleExecutor? executor = null;

			for (int i = 0; i < ids.Count; i++) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (known.Contains (ids[i]))
					continue;

				using var stream = await retrieve (i, cancellationToken).ConfigureAwait (false);

				executor ??= new RuleExecutor (archive, book, account, cancellationToken);
				if (executor.Deliver (ids[i], stream, cancellationToken) is not { } result)
					continue;

				folders.Add (result.Plan.FolderId);
				folders.UnionWith (result.Plan.CopyTo);
				Notify |= !result.Plan.SuppressNotification;
				FilteringError ??= result.FilteringError;
				delivered (archive, result.Entry);
			}

			Complete = true;
		}
	}
}
