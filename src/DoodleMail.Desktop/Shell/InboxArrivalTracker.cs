// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Compares consecutive Inbox samples per account during a desktop notification session.
	/// </summary>
	/// <remarks>
	/// Baselines live only in this tracker. The first sample for each account seeds the comparison
	/// without notifying the user about mail already present at startup.
	/// </remarks>
	internal sealed class InboxArrivalTracker
	{
		readonly Dictionary<Guid, (uint Validity, uint Next)> imap = new Dictionary<Guid, (uint, uint)> ();
		readonly HashSet<Guid> pop = [];

		/// <summary>
		/// Reports an advance in UIDNEXT within the same mailbox generation, never the first observation.
		/// </summary>
		/// <param name="account">The local account ID for this Inbox.</param>
		/// <param name="validity">The sampled Inbox UIDVALIDITY. A change establishes a new baseline.</param>
		/// <param name="next">The sampled UIDNEXT, not the UID of the newest message.</param>
		/// <returns>True if UIDNEXT increased since the previous sample in this generation.</returns>
		internal bool ObserveImap (Guid account, uint validity, uint next)
		{
			bool arrived = imap.TryGetValue (account, out var previous) && previous.Validity == validity && next > previous.Next;
			imap[account] = (validity, next);
			return arrived;
		}

		/// <summary>
		/// Reports unsuppressed deliveries after the initial download, not remote maildrop changes.
		/// </summary>
		/// <param name="account">The local account ID for this maildrop.</param>
		/// <param name="download">Committed progress, even if a later message failed.</param>
		/// <returns>True for a new delivery eligible for an alert after the first complete sample.</returns>
		internal bool ObservePop (Guid account, PopDownload download)
		{
			bool arrived = pop.Contains (account) && download.Notify;

			if (download.Complete)
				pop.Add (account);

			return arrived;
		}
	}
}
