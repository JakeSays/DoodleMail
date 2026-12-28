// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using MailKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Compiles an ordered set of POP3 rules for reuse across deliveries and previews.
	/// </summary>
	/// <remarks>
	/// Evaluation does not open folders, alter messages or notify the user. The caller must
	/// resolve destination IDs against the archive before applying a plan.
	/// </remarks>
	public sealed class RuleEngine
	{
		readonly List<(MailRule Rule, Func<RuleMatcher, bool?> When, Func<RuleMatcher, bool?>? Except)> rules = [];

		/// <summary>
		/// Validates the rule definitions and compiles their predicates in the supplied order.
		/// </summary>
		/// <exception cref="ArgumentException">
		/// A rule has an invalid identity, trigger, condition, action or destination.
		/// </exception>
		/// <exception cref="FormatException">
		/// A pattern is malformed or requires unsupported regular expression features.
		/// </exception>
		public RuleEngine (IEnumerable<MailRule> rules)
		{
			ArgumentNullException.ThrowIfNull (rules);

			var ids = new HashSet<Guid> ();

			foreach (var rule in rules) {
				ArgumentNullException.ThrowIfNull (rule);
				ArgumentException.ThrowIfNullOrWhiteSpace (rule.Name);
				ArgumentNullException.ThrowIfNull (rule.Actions);

				if (rule.Id == Guid.Empty || !ids.Add (rule.Id) || rule.AccountId == Guid.Empty)
					throw new ArgumentException ("Expected a unique rule ID and a valid receiving account.", nameof (rules));

				if (rule.Triggers == 0 || (rule.Triggers & ~(RuleTrigger.Delivery | RuleTrigger.Manual)) != 0)
					throw new ArgumentException ("Select a delivery or manual trigger.", nameof (rules));

				var actions = rule.Actions;

				if (actions.CopyTo.IsDefault || actions.CopyTo.Any (InvalidDestination) ||
					actions.MoveTo is long destination && InvalidDestination (destination))
					throw new ArgumentException ("Select a local destination other than Outbox.", nameof (rules));

				if (!actions.MoveTo.HasValue && actions.CopyTo.IsEmpty && !actions.MarkRead.HasValue &&
					!actions.Flag.HasValue && !actions.SuppressNotification && !rule.StopProcessing)
					throw new ArgumentException ("A rule must specify at least one action.", nameof (rules));

				this.rules.Add ((rule, RuleMatcher.Compile (rule.When), rule.Except == null ? null : RuleMatcher.Compile (rule.Except)));
			}
		}

		static bool InvalidDestination (long folderId) => folderId <= 0 || folderId == LocalMailbox.Outbox;

		/// <summary>
		/// Plans a delivery or manual run against the original message and membership flags.
		/// </summary>
		/// <remarks>
		/// Only a definite match without an exception applies. Messages of unknown origin are
		/// not implicitly assigned to any POP3 account. Cancellation produces no partial plan.
		/// </remarks>
		/// <param name="message">The caller-owned message and immutable inputs for this run.</param>
		/// <param name="trigger">Exactly one of delivery or manual processing.</param>
		/// <param name="now">Common reference time for age tests in this batch.</param>
		/// <param name="cancellationToken">A token checked between rules and while examining MIME content.</param>
		/// <returns>The final placement and flags, unchanged if no rules matched.</returns>
		public RuleExecutionPlan Evaluate (RuleMessage message, RuleTrigger trigger, DateTimeOffset now, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (message);
			ArgumentNullException.ThrowIfNull (message.Message);
			ArgumentOutOfRangeException.ThrowIfNegative (message.Size);
			ArgumentOutOfRangeException.ThrowIfNegativeOrZero (message.FolderId);

			if (trigger is not (RuleTrigger.Delivery or RuleTrigger.Manual))
				throw new ArgumentOutOfRangeException (nameof (trigger));

			if (message.AccountId == Guid.Empty || trigger == RuleTrigger.Delivery && message.AccountId == null)
				throw new ArgumentException ("Delivery requires a receiving account.", nameof (message));

			var matcher = new RuleMatcher (message, now, cancellationToken);
			var matched = ImmutableArray.CreateBuilder<Guid> ();
			var copies = new HashSet<long> ();
			var folder = message.FolderId;
			var flags = message.Flags;
			bool suppress = false;

			foreach (var (rule, when, except) in rules) {
				cancellationToken.ThrowIfCancellationRequested ();

				if (!rule.Enabled || (rule.Triggers & trigger) == 0 || message.AccountId == null ||
					rule.AccountId.HasValue && rule.AccountId != message.AccountId)
					continue;

				if (when (matcher) != true || except != null && except (matcher) != false)
					continue;

				var actions = rule.Actions;

				matched.Add (rule.Id);
				folder = actions.MoveTo ?? folder;
				copies.UnionWith (actions.CopyTo);

				if (actions.MarkRead is bool read)
					flags = read ? flags | MessageFlags.Seen : flags & ~MessageFlags.Seen;

				if (actions.Flag is bool flag)
					flags = flag ? flags | MessageFlags.Flagged : flags & ~MessageFlags.Flagged;

				suppress |= actions.SuppressNotification;

				if (rule.StopProcessing)
					break;
			}

			cancellationToken.ThrowIfCancellationRequested ();

			copies.Remove (folder);

			return new RuleExecutionPlan (folder, [.. copies], flags, suppress, matched.ToImmutable ()) { Verdict = message.Verdict };
		}
	}
}
