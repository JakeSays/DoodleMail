// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using MailKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Describes a matching folder membership and the final decision for its original flags.
	/// </summary>
	public sealed record RuleMatch (long Uid, Guid EmailId, string Subject, string Sender, MessageFlags Flags, RuleExecutionPlan Plan);

	/// <summary>
	/// Holds the decisions for a single local folder without retaining open messages or a database transaction.
	/// </summary>
	public sealed class RulePreview
	{
		readonly LocalStore? archive;
		readonly long folder;

		/// <summary>
		/// Gets the number of downloaded messages examined in the selected account scope.
		/// </summary>
		public int Examined { get; }

		/// <summary>
		/// Gets the matching messages in descending folder UID order.
		/// </summary>
		public ImmutableArray<RuleMatch> Matches { get; }

		/// <summary>
		/// Captures a read-only test when no archive is supplied, or a pending manual run otherwise.
		/// </summary>
		internal RulePreview (LocalStore? archive, long folder, int examined, ImmutableArray<RuleMatch> matches)
		{
			this.archive = archive;
			this.folder = folder;
			Examined = examined;
			Matches = matches;
		}

		/// <summary>
		/// Applies selected decisions from a preview of saved manual rules in one transaction.
		/// </summary>
		/// <remarks>
		/// The caller must keep the archive open. Cancellation before commit, stale source flags,
		/// missing memberships or missing destinations leave the entire selection unchanged.
		/// </remarks>
		/// <param name="uids">Folder-local UIDs of the matches to apply.</param>
		/// <param name="cancellationToken">Cancels before commitment.</param>
		/// <returns>The persistent IDs of folders actually changed.</returns>
		public IReadOnlySet<long> Apply (IEnumerable<long> uids, CancellationToken cancellationToken = default)
		{
			if (archive == null)
				throw new InvalidOperationException ("A draft rule can only be previewed.");

			var selected = uids.ToHashSet ();
			var matches = Matches.Where (match => selected.Contains (match.Uid)).ToArray ();

			if (selected.Count != matches.Length)
				throw new ArgumentException ("Select only messages in this preview.", nameof (uids));

			return archive.ApplyRules (folder, matches, cancellationToken);
		}
	}
}
