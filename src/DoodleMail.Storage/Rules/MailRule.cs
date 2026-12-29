// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using MailKit;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Selects when a rule runs. An on-demand POP3 download is still a delivery.
	/// </summary>
	[Flags]
	public enum RuleTrigger
	{
		/// <summary>
		/// Filter newly received messages.
		/// </summary>
		Delivery = 1,

		/// <summary>
		/// Reapply rules to messages explicitly selected by the user.
		/// </summary>
		Manual = 2
	}

	/// <summary>
	/// Describes the local changes requested by one rule.
	/// </summary>
	/// <remarks>
	/// Destinations are persistent local folder IDs, including those of Archive, Junk Mail
	/// and Trash, not names or message UIDs. Null flag changes leave earlier decisions intact.
	/// </remarks>
	/// <param name="MoveTo">The new primary folder, or null to leave it unchanged.</param>
	/// <param name="MarkRead">Whether to mark the message read or unread.</param>
	/// <param name="Flag">Whether to set or clear the follow-up flag.</param>
	/// <param name="SuppressNotification">Whether to suppress the new mail alert.</param>
	public sealed record RuleActions (long? MoveTo = null, bool? MarkRead = null, bool? Flag = null, bool SuppressNotification = false)
	{
		/// <summary>
		/// Gets the additional folders that should receive a copy.
		/// </summary>
		public ImmutableArray<long> CopyTo { get; init; } = [];
	}

	/// <summary>
	/// Defines one user rule. Its position in the supplied rule list determines its priority.
	/// </summary>
	/// <param name="Id">Stable identity retained across edits and reordering.</param>
	/// <param name="Name">The user-visible name.</param>
	/// <param name="When">The condition that must match the original message.</param>
	/// <param name="Actions">Changes to request if the rule matches.</param>
	public sealed record MailRule (Guid Id, string Name, RuleCondition When, RuleActions Actions)
	{
		readonly bool? stopProcessing;

		/// <summary>
		/// Gets the receiving POP3 account ID, or null for all POP3 accounts.
		/// </summary>
		public Guid? AccountId { get; init; }

		/// <summary>
		/// Gets whether the engine should evaluate this rule.
		/// </summary>
		public bool Enabled { get; init; } = true;

		/// <summary>
		/// Gets the operations during which this rule applies.
		/// </summary>
		public RuleTrigger Triggers { get; init; } = RuleTrigger.Delivery | RuleTrigger.Manual;

		/// <summary>
		/// Gets the optional exception. When present it must be known to be false for the rule to apply.
		/// </summary>
		public RuleCondition? Except { get; init; }

		/// <summary>
		/// Gets whether a match stops later rules. By default only moves stop processing.
		/// </summary>
		public bool StopProcessing {
			get => stopProcessing ?? Actions.MoveTo.HasValue;
			init => stopProcessing = value;
		}
	}

	/// <summary>
	/// Supplies the original message and membership state for a single evaluation.
	/// </summary>
	/// <remarks>
	/// The caller retains ownership of the MIME message and must keep any backing stream open
	/// during evaluation. A missing body means MIME content is unavailable, not empty.
	/// </remarks>
	/// <param name="Message">The parsed MIME message, possibly backed by the original stream.</param>
	/// <param name="AccountId">The receiving account, or null for mail of unknown origin.</param>
	/// <param name="Size">Original message size in bytes.</param>
	/// <param name="Received">The actual delivery time, independent of the sender's Date header.</param>
	/// <param name="FolderId">The original local folder ID, normally Inbox for new mail.</param>
	/// <param name="Flags">The initial membership flags. New mail defaults to unread.</param>
	public sealed record RuleMessage (MimeMessage Message, Guid? AccountId, long Size, DateTimeOffset Received,
		long FolderId = LocalMailbox.Inbox, MessageFlags Flags = MessageFlags.None)
	{
		/// <summary>
		/// Gets the account's own addresses for visible To and Cc matching, or null if unavailable.
		/// </summary>
		public IReadOnlySet<string>? Identities { get; init; }

		/// <summary>
		/// Gets pre-resolved, case-insensitive mailbox sets for contact conditions.
		/// Missing sets are unknown, distinct from known empty lists.
		/// </summary>
		public IReadOnlyDictionary<RuleCondition.Contact, IReadOnlySet<string>>? Contacts { get; init; }

		/// <summary>
		/// Gets the local verdict, or null when classification is disabled or unavailable.
		/// </summary>
		public JunkVerdict? Verdict { get; init; }
	}

	/// <summary>
	/// Describes the final placement, flags and notification decision without modifying the archive.
	/// </summary>
	/// <param name="FolderId">The final primary local folder ID.</param>
	/// <param name="CopyTo">Distinct additional folder IDs, excluding the primary destination.</param>
	/// <param name="Flags">Initial flags for the resulting memberships, independent after delivery.</param>
	/// <param name="SuppressNotification">Whether junk policy or a matched rule suppressed the delivery alert.</param>
	/// <param name="MatchedRules">Stable IDs of rules applied, in execution order.</param>
	public sealed record RuleExecutionPlan (long FolderId, ImmutableArray<long> CopyTo, MessageFlags Flags,
		bool SuppressNotification, ImmutableArray<Guid> MatchedRules)
	{
		/// <summary>
		/// Gets the verdict at evaluation time, independent of later feedback or changes to sender lists.
		/// </summary>
		public JunkVerdict? Verdict { get; init; }
	}
}
