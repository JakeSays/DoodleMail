// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;
using MailKit.Net.Imap.Offline;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reuses extracted passages across serialized Scout searches in one window.
	/// </summary>
	/// <remarks>
	/// Never store queries, rankings, folder positions or message text on disk. The
	/// caller rechecks current membership and verifies evidence against the original.
	/// </remarks>
	internal sealed class ScoutPassageCache
	{
		const int Budget = 32 * 1024 * 1024;
		readonly Dictionary<Key, string[]> entries = [];
		readonly Queue<(Key Key, int Size)> order = [];
		int size;

		readonly record struct Key (Guid? Account, Guid Id, Stamp Version, EmbeddingProfile? Profile);

		/// <summary>
		/// Identifies the current IMAP original or reference. Archive bytes are immutable
		/// for an email ID and use the default stamp.
		/// </summary>
		internal readonly record struct Stamp (DateTime Modified, long Length, bool Prefetched);

		/// <summary>
		/// Inventories the pinned offline cache's original references and automatic
		/// downloads once per account per search, without opening any MIME files.
		/// </summary>
		/// <remarks>
		/// A section or preview alone cannot pass Scout's reader verification.
		/// Only MailKit opens the content, including resolving shared blobs.
		/// </remarks>
		internal static Dictionary<Guid, Stamp> Originals (MailAccount account, CancellationToken cancellationToken)
		{
			var directory = new DirectoryInfo (Path.Combine (ImapInbox.DirectoryFor (account), "messages"));
			var originals = new Dictionary<Guid, Stamp> ();

			foreach (var file in directory.EnumerateFiles ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (file.Extension is not (".ref" or ".auto") || !file.Exists ||
					!Guid.TryParseExact (Path.GetFileNameWithoutExtension (file.Name), "N", out var key))
					continue;

				var stamp = new Stamp (file.LastWriteTimeUtc, file.Length, file.Extension == ".auto");

				if (stamp.Prefetched || !originals.ContainsKey (key))
					originals[key] = stamp;
			}

			return originals;
		}

		IEnumerable<(int Position, string Text)> Extract (Key key, CachedBody body,
			Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			var passages = new List<string> ();
			long bytes = 256;

			foreach (var passage in body.Passages (split, cancellationToken)) {
				// Stream unusually large messages without letting one evict the entire cache.
				bytes += 32L + sizeof (char) * (long) passage.Text.Length;
				if (bytes <= Budget / 8)
					passages.Add (passage.Text);

				yield return passage;
			}

			if (bytes > Budget / 8 || passages.Count == 0 || body.MissingImapText || entries.ContainsKey (key))
				yield break;

			while (size + bytes > Budget) {
				var oldest = order.Dequeue ();

				entries.Remove (oldest.Key);
				size -= oldest.Size;
			}

			entries.Add (key, passages.ToArray ());
			order.Enqueue ((key, (int) bytes));
			size += (int) bytes;
		}

		/// <summary>
		/// Reads only missing bodies under the borrowed lease. Enumerate the returned
		/// passages after releasing it so tokenization and inference cannot block refreshes.
		/// </summary>
		/// <remarks>
		/// Archive copies share an email ID. IMAP keys are account-specific and only
		/// reusable while the original is present in this search's inventory.
		/// </remarks>
		internal async Task<(IEnumerable<(int Position, string Text)> Passages, int Reused)> ReadAsync (
			LocalStore archive, Guid? account, OfflineImapAccount? cache, Dictionary<Guid, Stamp>? originals,
			IReadOnlyDictionary<int, object> page, EmbeddingProfile? profile,
			Func<string, CancellationToken, IEnumerable<string>> split, CancellationToken cancellationToken)
		{
			var rows = new List<IEnumerable<(int Position, string Text)>> (page.Count);
			int reused = 0;

			foreach (var (position, item) in page) {
				cancellationToken.ThrowIfCancellationRequested ();

				Key key;

				if (item is ArchiveRow local && cache == null)
					key = new Key (null, local.EmailId, default, profile);
				else if (item is InboxRow { Deleted: false } remote && cache != null && originals != null && originals.TryGetValue (remote.Key, out var stamp))
					key = new Key (account, remote.Key, stamp, profile);
				else
					continue;

				if (entries.TryGetValue (key, out var cached)) {
					rows.Add (cached.Select (text => (position, text)));
					reused++;
					continue;
				}

				var body = new CachedBody ();

				if (cache == null)
					body.AddLocal (archive, position, key.Id, cancellationToken);
				else
					await body.AddImapAsync (cache, position, key.Id, cancellationToken).ConfigureAwait (false);

				rows.Add (Extract (key, body, split, cancellationToken));
			}

			return (rows.SelectMany (row => row), reused);
		}
	}
}
