// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Reports one committed POP3 delivery, regardless of how many folders received it.
	/// </summary>
	/// <param name="Entry">The primary membership, with its folder-local UID.</param>
	/// <param name="Plan">The placement and notification decision actually applied.</param>
	/// <param name="FilteringError">Why the message was kept unread in Inbox instead of applying rules, or null.</param>
	public sealed record PopDelivery (ArchiveRow Entry, RuleExecutionPlan Plan, string? FilteringError);

	/// <summary>
	/// Applies a snapshot of delivery rules and referenced address books to one POP3 retrieval.
	/// </summary>
	/// <remarks>
	/// Construct a new executor for each retrieval. Folder IDs are resolved inside each message's
	/// write transaction so deleting a folder during a download cannot cause partial filing.
	/// </remarks>
	public sealed class RuleExecutor
	{
		static readonly RuleExecutionPlan Inbox = new RuleExecutionPlan (LocalMailbox.Inbox, [], MessageFlags.None, false, []);
		readonly Dictionary<RuleCondition.Contact, IReadOnlySet<string>> contacts = [];
		readonly IReadOnlySet<string>? identities;
		readonly LocalStore archive;
		readonly Guid accountId;
		readonly JunkSettings settings = new JunkSettings ();
		readonly JunkClassifier? classifier;
		readonly RuleEngine? engine;
		readonly string? loadError;

		/// <summary>
		/// Prepares incoming rules for the receiving profile without contacting any mail or contacts provider.
		/// </summary>
		/// <param name="archive">The caller-owned local archive.</param>
		/// <param name="book">The profile and contact cache used to resolve conditions.</param>
		/// <param name="account">The POP3 account that owns this maildrop.</param>
		/// <param name="cancellationToken">Cancels preparation before any mail is filed.</param>
		public RuleExecutor (LocalStore archive, AccountBook book, MailAccount account, CancellationToken cancellationToken = default)
		{
			if (account.Provider != MailHost.Pop3 || account.Id == Guid.Empty)
				throw new ArgumentException ("Select a receiving POP3 account.", nameof (account));

			cancellationToken.ThrowIfCancellationRequested ();

			this.archive = archive;
			accountId = account.Id;

			try {
				settings = archive.GetJunkSettings (accountId);
				if (settings.Enabled)
					classifier = archive.LoadJunkClassifier (cancellationToken);

				var rules = archive.LoadRules (out var compiled);
				var conditions = new HashSet<RuleCondition.Contact> ();
				bool needsIdentities = false;

				foreach (var rule in rules) {
					if (!rule.Enabled || !rule.Triggers.HasFlag (RuleTrigger.Delivery) || rule.AccountId != null && rule.AccountId != accountId)
						continue;

					engine = compiled;
					CollectInputs (rule.When, conditions, ref needsIdentities);
					CollectInputs (rule.Except, conditions, ref needsIdentities);
				}

				if (needsIdentities)
					identities = book.GetSendingIdentities ([account]).Select (identity => identity.Address).ToHashSet (StringComparer.OrdinalIgnoreCase);

				foreach (var contact in conditions) {
					if (book.ReadRuleAddresses (contact, cancellationToken) is { } addresses)
						contacts.Add (contact, addresses);
				}
			} catch (Exception ex) when (ex is InvalidDataException or SqliteException or IOException or UnauthorizedAccessException or JsonException or NotSupportedException) {
				loadError = ex.Message;
			}
		}

		/// <summary>
		/// Collects the contact sets and identity requirement for a delivery or archived-message preview.
		/// </summary>
		internal static void CollectInputs (RuleCondition? condition, HashSet<RuleCondition.Contact> contacts, ref bool identities)
		{
			switch (condition) {
			case RuleCondition.Group group:
				foreach (var child in group.Children)
					CollectInputs (child, contacts, ref identities);
				break;
			case RuleCondition.Not not:
				CollectInputs (not.Operand, contacts, ref identities);
				break;
			case RuleCondition.AddressedToMe:
				identities = true;
				break;
			case RuleCondition.Contact contact:
				contacts.Add (contact);
				break;
			}
		}

		/// <summary>
		/// Files the original bytes, final memberships and account receipt in one transaction.
		/// </summary>
		/// <remarks>
		/// A filtering failure delivers to Inbox with a warning. Cancellation or a failed write
		/// before commit leaves the UIDL eligible for retry. Notify only after a non-null result.
		/// </remarks>
		/// <param name="uidl">The server's case-sensitive identifier within this account.</param>
		/// <param name="source">The caller-owned stream positioned at the original message.</param>
		/// <param name="cancellationToken">Cancels evaluation or filing before commit.</param>
		/// <returns>The committed result, or null if another retrieval already recorded this UIDL.</returns>
		public PopDelivery? Deliver (string uidl, Stream source, CancellationToken cancellationToken = default)
		{
			ArgumentException.ThrowIfNullOrEmpty (uidl);
			cancellationToken.ThrowIfCancellationRequested ();

			return archive.WriteMessages ((tx, paths) => {
				var plan = Inbox;
				string? error = loadError;
				var entry = archive.Append (tx, paths, source.CopyTo, LocalMailbox.Inbox, accountId, uidl, true, false, null,
					cancellationToken, filter: (message, size, received) => {
						(plan, error) = PlanDelivery (tx, message, size, received, cancellationToken);

						return plan;
					});

				if (entry == null)
					return null;

				if (!plan.MatchedRules.IsEmpty || plan.Verdict?.Classification == JunkClassification.Junk || error != null)
					LocalStore.RecordRuleActivity (tx, entry.EmailId, RuleTrigger.Delivery, LocalMailbox.Inbox, MessageFlags.None, plan, error != null);

				return new PopDelivery (entry, plan, error);
			}, cancellationToken);
		}

		(RuleExecutionPlan, string?) PlanDelivery (SqliteTransaction tx, MimeMessage? message, long size, DateTimeOffset received,
			CancellationToken cancellationToken)
		{
			if (engine == null && classifier == null || loadError != null)
				return (Inbox, loadError);

			if (message == null)
				return (Inbox, "Cannot inspect the message's MIME structure.");

			RuleExecutionPlan plan;

			try {
				var verdict = classifier?.Classify (message, settings, cancellationToken);
				bool junk = verdict?.Classification == JunkClassification.Junk;
				var folder = junk ? LocalStore.JunkFolderId (tx) : LocalMailbox.Inbox;

				if (engine == null || junk && !settings.RunRulesOnJunk)
					return (Inbox with { FolderId = folder, SuppressNotification = junk, Verdict = verdict }, null);

				var input = new RuleMessage (message, accountId, size, received, folder) {
					Contacts = contacts, Identities = identities, Verdict = verdict
				};

				plan = engine.Evaluate (input, RuleTrigger.Delivery, received, cancellationToken);

				if (junk)
					plan = plan with { SuppressNotification = true };
			} catch (Exception ex) when (ex is FormatException or IOException or ArgumentException or NotSupportedException or RegexMatchTimeoutException or FolderNotFoundException) {
				return (Inbox, ex.Message);
			}

			if (plan.FolderId != LocalMailbox.Inbox || !plan.CopyTo.IsEmpty) {
				using var cmd = tx.Connection!.CreateCommand ();

				cmd.Transaction = tx;
				cmd.CommandText = "SELECT 1 FROM mailboxes WHERE id=$id";
				cmd.Parameters.Add ("$id", SqliteType.Integer);

				foreach (var folder in plan.CopyTo.Prepend (plan.FolderId)) {
					cmd.Parameters["$id"].Value = folder;

					if (cmd.ExecuteScalar () == null)
						return (Inbox, $"Mail rule destination {folder} no longer exists.");
				}
			}

			return (plan, null);
		}
	}
}
