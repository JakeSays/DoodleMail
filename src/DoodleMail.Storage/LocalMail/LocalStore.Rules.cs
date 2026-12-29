// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Immutable;
using System.Text.Json;
using MailKit;
using Microsoft.Data.Sqlite;
using MimeKit;

namespace DoodleMail.Storage {
	/// <summary>
	/// Describes a committed rule decision for one archived message, shared across moves and copies.
	/// </summary>
	/// <remarks>
	/// The subject and receiving account come from the archive at read time. The activity log stores
	/// rule and folder IDs, not names, conditions, message content or exception text.
	/// </remarks>
	/// <param name="Recorded">UTC time of the decision.</param>
	/// <param name="EmailId">Archive-wide message ID, not a folder UID or MIME Message-Id.</param>
	/// <param name="AccountId">Receiving POP3 account from the linked receipt.</param>
	/// <param name="Subject">Current archived subject for display.</param>
	/// <param name="Trigger">Delivery or an explicitly applied manual run.</param>
	/// <param name="Source">Original folder ID, or Inbox for delivery.</param>
	/// <param name="OriginalFlags">Flags before the rules ran.</param>
	/// <param name="Plan">Resolved placement, flags, notification decision and ordered matching rule IDs.</param>
	/// <param name="Failed">Whether filtering failed and the message was delivered to Inbox instead.</param>
	public sealed record RuleActivity (DateTimeOffset Recorded, Guid EmailId, Guid AccountId, string Subject, RuleTrigger Trigger,
		long Source, MessageFlags OriginalFlags, RuleExecutionPlan Plan, bool Failed);

	public sealed partial class LocalStore
	{
		/// <summary>
		/// Records a match or Inbox fallback in the same transaction as the resulting memberships.
		/// </summary>
		internal static void RecordRuleActivity (SqliteTransaction transaction, Guid emailId, RuleTrigger trigger, long source,
			MessageFlags originalFlags, RuleExecutionPlan plan, bool failed)
		{
			using var cmd = transaction.Connection!.CreateCommand ();

			cmd.Transaction = transaction;
			cmd.CommandText = """
				INSERT INTO rule_activity(email,recorded,trigger_kind,source,original_flags,plan,failed)
				VALUES ($email,$time,$trigger,$source,$flags,$plan,$failed);
				DELETE FROM rule_activity WHERE id <= (SELECT id FROM rule_activity ORDER BY id DESC LIMIT 1 OFFSET 500);
				""";
			cmd.Parameters.AddWithValue ("$email", emailId.ToString ("N"));
			cmd.Parameters.AddWithValue ("$time", DateTimeOffset.UtcNow.UtcTicks);
			cmd.Parameters.AddWithValue ("$trigger", (int) trigger);
			cmd.Parameters.AddWithValue ("$source", source);
			cmd.Parameters.AddWithValue ("$flags", (int) originalFlags);
			cmd.Parameters.AddWithValue ("$plan", JsonSerializer.Serialize (plan, RuleJson.Default.RuleExecutionPlan));
			cmd.Parameters.AddWithValue ("$failed", failed);
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Reads recent rule decisions, newest first, optionally restricted to one receiving account or message.
		/// </summary>
		/// <remarks>
		/// The local archive retains at most 500 decisions across all accounts. Removing the last copy
		/// of a message removes its history. Previews and duplicate POP3 downloads create no entries.
		/// </remarks>
		/// <param name="account">Receiving account ID, or null for all accounts.</param>
		/// <param name="emailId">Archive-wide message ID, or null for all messages.</param>
		/// <returns>A snapshot of matching decisions without opening any MIME files.</returns>
		public RuleActivity[] ReadRuleActivity (Guid? account = null, Guid? emailId = null)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var entries = new List<RuleActivity> ();

			cmd.CommandText = """
				SELECT a.recorded,a.email,p.account,e.subject,a.trigger_kind,a.source,a.original_flags,a.plan,a.failed
				FROM rule_activity a JOIN emails e ON e.id=a.email JOIN pop_receipts p ON p.email=a.email
				WHERE ($account IS NULL OR p.account=$account) AND ($email IS NULL OR a.email=$email)
				ORDER BY a.id DESC
				""";
			cmd.Parameters.AddWithValue ("$account", (object?) account ?? DBNull.Value);
			cmd.Parameters.AddWithValue ("$email", (object?) emailId?.ToString ("N") ?? DBNull.Value);

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				var plan = JsonSerializer.Deserialize (reader.GetString (7), RuleJson.Default.RuleExecutionPlan);

				if (plan == null || plan.MatchedRules.IsDefault || plan.CopyTo.IsDefault)
					throw new InvalidDataException ("Invalid rule activity.");

				entries.Add (new RuleActivity (new DateTimeOffset (reader.GetInt64 (0), TimeSpan.Zero), Guid.ParseExact (reader.GetString (1), "N"),
					reader.GetGuid (2), reader.GetString (3), (RuleTrigger) reader.GetInt32 (4), reader.GetInt64 (5),
					(MessageFlags) reader.GetInt32 (6), plan, reader.GetBoolean (8)));
			}

			return entries.ToArray ();
		}

		/// <summary>
		/// Reads the ordered rule definitions, retaining references to folders that no longer exist.
		/// </summary>
		/// <returns>A snapshot independent of later edits.</returns>
		/// <exception cref="InvalidDataException">
		/// The saved rules cannot be decoded or validated.
		/// </exception>
		public MailRule[] LoadRules ()
		{
			return LoadRules (out _);
		}

		/// <summary>
		/// Loads and compiles the same snapshot for use throughout a retrieval.
		/// </summary>
		/// <param name="engine">The validated rules in execution order.</param>
		/// <returns>The definitions used to resolve contact and identity conditions.</returns>
		internal MailRule[] LoadRules (out RuleEngine engine)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT definitions FROM mail_rules WHERE id=1";

			try {
				var rules = cmd.ExecuteScalar () is string json ?
					JsonSerializer.Deserialize (json, RuleJson.Default.MailRuleArray) ?? throw new InvalidDataException ("Missing mail rules.") : [];

				engine = new RuleEngine (rules);

				return rules;
			} catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or NotSupportedException) {
				throw new InvalidDataException ("Cannot read the saved mail rules.", ex);
			}
		}

		/// <summary>
		/// Validates and atomically replaces the ordered rules without processing any archived messages.
		/// </summary>
		/// <param name="rules">Definitions in execution order, including disabled rules.</param>
		public void SaveRules (IEnumerable<MailRule> rules)
		{
			var snapshot = rules.ToArray ();

			_ = new RuleEngine (snapshot);

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "INSERT OR REPLACE INTO mail_rules(id,definitions) VALUES (1,$rules)";
			cmd.Parameters.AddWithValue ("$rules", JsonSerializer.Serialize (snapshot, RuleJson.Default.MailRuleArray));
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Looks up the receiving POP3 account shared by all memberships of an archived message.
		/// </summary>
		/// <param name="emailId">The archive-wide ID, not the MIME Message-Id or a folder UID.</param>
		/// <returns>The recorded account, or null for older downloads and mail of unknown origin.</returns>
		public Guid? GetReceivingAccount (Guid emailId)
		{
			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();

			cmd.CommandText = "SELECT account FROM pop_receipts WHERE email=$id";
			cmd.Parameters.AddWithValue ("$id", emailId.ToString ("N"));

			return cmd.ExecuteScalar () is string account ? Guid.Parse (account) : null;
		}

		/// <summary>
		/// Tests a draft or previews the saved manual rules against downloaded mail in one local folder.
		/// </summary>
		/// <remarks>
		/// Only linked POP3 receipts establish the receiving account. A draft is tested even if disabled
		/// or delivery-only, but its preview cannot be applied. No read flags or memberships are changed.
		/// </remarks>
		/// <param name="book">The caller's account and contact cache.</param>
		/// <param name="folder">Persistent local source folder ID.</param>
		/// <param name="account">The receiving account to examine, or null for all POP3 accounts.</param>
		/// <param name="draft">An isolated rule to test instead of the saved definitions.</param>
		/// <param name="cancellationToken">Cancels loading and evaluation.</param>
		/// <returns>The original membership identities and proposed actions for matching messages.</returns>
		public RulePreview PreviewRules (AccountBook book, long folder, Guid? account, MailRule? draft = null, CancellationToken cancellationToken = default)
		{
			return PreviewRulesCore (book, folder, account, draft, null, cancellationToken);
		}

		/// <summary>
		/// Previews enabled manual rules on selected POP3 messages in one local folder.
		/// </summary>
		/// <remarks>
		/// Each membership is examined at most once, using the receiving account recorded at delivery.
		/// Missing memberships and messages without a linked POP3 receipt are skipped. An empty
		/// selection never means the whole folder. No changes are made until the preview is applied.
		/// </remarks>
		/// <param name="book">The caller's account and contact cache.</param>
		/// <param name="folder">Persistent local source folder ID.</param>
		/// <param name="uids">Folder-local UIDs, not sequence positions or archive-wide email IDs.</param>
		/// <param name="cancellationToken">Cancels loading and evaluation.</param>
		/// <returns>The matching memberships and proposed actions within the selection.</returns>
		public RulePreview PreviewSelectedRules (AccountBook book, long folder, long[] uids, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (uids);

			return PreviewRulesCore (book, folder, null, null, uids, cancellationToken);
		}

		RulePreview PreviewRulesCore (AccountBook book, long folder, Guid? account, MailRule? draft, long[]? uids, CancellationToken cancellationToken)
		{
			if (folder == LocalMailbox.Outbox)
				throw new ArgumentException ("Cannot run rules on the submission queue.", nameof (folder));

			cancellationToken.ThrowIfCancellationRequested ();

			RuleEngine engine;
			MailRule[] rules;

			if (draft == null) {
				rules = LoadRules (out engine);
			} else {
				rules = [draft with { Enabled = true, Triggers = RuleTrigger.Manual }];
				engine = new RuleEngine (rules);
			}

			var conditions = new HashSet<RuleCondition.Contact> ();
			var contacts = new Dictionary<RuleCondition.Contact, IReadOnlySet<string>> ();
			var identities = new Dictionary<Guid, IReadOnlySet<string>> ();
			var policies = new Dictionary<Guid, JunkSettings> ();
			JunkClassifier? classifier = null;
			bool needsVerdict = false;
			bool needsIdentities = false;

			foreach (var rule in rules) {
				if (!rule.Enabled || !rule.Triggers.HasFlag (RuleTrigger.Manual) || account != null && rule.AccountId != null && rule.AccountId != account)
					continue;

				RuleExecutor.CollectInputs (rule.When, conditions, ref needsIdentities);
				RuleExecutor.CollectInputs (rule.Except, conditions, ref needsIdentities);
				needsVerdict |= UsesVerdict (rule.When) || UsesVerdict (rule.Except);
			}

			if (needsIdentities) {
				foreach (var profile in book.List ().Where (p => p.Provider == MailHost.Pop3 && (account == null || account == p.Id)))
					identities.Add (profile.Id, book.GetSendingIdentities ([profile]).Select (identity => identity.Address).ToHashSet (StringComparer.OrdinalIgnoreCase));
			}

			foreach (var contact in conditions) {
				if (book.ReadRuleAddresses (contact, cancellationToken) is { } addresses)
					contacts.Add (contact, addresses);
			}

			using var db = OpenDatabase ();
			using var cmd = db.CreateCommand ();
			var matches = ImmutableArray.CreateBuilder<RuleMatch> ();
			var now = DateTimeOffset.Now;
			int examined = 0;

			cmd.CommandText = $"""
				SELECT m.uid,e.id,e.subject,e.sender,e.internal_ticks,e.size,m.unread,m.flagged,m.answered,p.account
				FROM memberships m JOIN emails e ON e.id=m.email JOIN pop_receipts p ON p.email=e.id
				WHERE m.mailbox=$folder AND m.deleted=0 AND ($account IS NULL OR p.account=$account)
				{(uids == null ? string.Empty : "AND m.uid IN (SELECT value FROM json_each($uids))")}
				ORDER BY m.uid DESC
				""";
			cmd.Parameters.AddWithValue ("$folder", folder);
			cmd.Parameters.AddWithValue ("$account", (object?) account ?? DBNull.Value);
			if (uids != null)
				cmd.Parameters.AddWithValue ("$uids", JsonSerializer.Serialize (uids, StorageJson.Default.Int64Array));

			using var reader = cmd.ExecuteReader ();

			while (reader.Read ()) {
				cancellationToken.ThrowIfCancellationRequested ();

				var email = Guid.ParseExact (reader.GetString (1), "N");
				var received = new DateTimeOffset (reader.GetInt64 (4), TimeSpan.Zero);
				var flags = MemberFlags (reader.GetBoolean (6), false, reader.GetBoolean (7), reader.GetBoolean (8));
				var owner = reader.GetGuid (9);
				using var file = OpenMessage (email);
				using var message = MimeMessage.Load (file, MimeContentStorage.Source, cancellationToken);
				JunkVerdict? verdict = null;

				if (needsVerdict) {
					if (!policies.TryGetValue (owner, out var policy))
						policies.Add (owner, policy = GetJunkSettings (owner));

					if (policy.Enabled) {
						classifier ??= LoadJunkClassifier (cancellationToken);
						verdict = classifier.Classify (message, policy, cancellationToken);
					}
				}

				var input = new RuleMessage (message, owner, reader.GetInt64 (5), received, folder, flags) {
					Contacts = contacts, Identities = identities.GetValueOrDefault (owner), Verdict = verdict
				};
				var plan = engine.Evaluate (input, RuleTrigger.Manual, now, cancellationToken);

				examined++;

				if (!plan.MatchedRules.IsEmpty)
					matches.Add (new RuleMatch (reader.GetInt64 (0), email, reader.GetString (2), reader.GetString (3), flags, plan));
			}

			return new RulePreview (draft == null ? this : null, folder, examined, matches.ToImmutable ());
		}

		static bool UsesVerdict (RuleCondition? condition) => condition switch {
			RuleCondition.Classification or RuleCondition.JunkProbability => true,
			RuleCondition.Not not => UsesVerdict (not.Operand),
			RuleCondition.Group group => group.Children.Any (UsesVerdict),
			_ => false
		};

		/// <summary>
		/// Rechecks selected source UIDs and flags and commits the exact previewed decisions together.
		/// </summary>
		internal IReadOnlySet<long> ApplyRules (long folder, RuleMatch[] matches, CancellationToken cancellationToken)
		{
			using var db = OpenDatabase ();
			using var transaction = db.BeginTransaction ();
			using var cmd = db.CreateCommand ();
			var changed = new HashSet<long> ();

			cmd.Transaction = transaction;
			cmd.Parameters.AddWithValue ("$source", folder);
			cmd.Parameters.Add ("$original", SqliteType.Integer);
			cmd.Parameters.Add ("$id", SqliteType.Text);
			cmd.Parameters.Add ("$mailbox", SqliteType.Integer);
			cmd.Parameters.Add ("$uid", SqliteType.Integer);
			cmd.Parameters.Add ("$recipients", SqliteType.Text);
			cmd.Parameters.Add ("$unread", SqliteType.Integer);
			cmd.Parameters.Add ("$flagged", SqliteType.Integer);
			cmd.Parameters.Add ("$answered", SqliteType.Integer);
			cmd.Parameters.AddWithValue ("$deleted", false);

			foreach (var match in matches) {
				cancellationToken.ThrowIfCancellationRequested ();

				var plan = match.Plan;
				bool keep = plan.FolderId == folder || plan.CopyTo.Contains (folder);

				cmd.CommandText = """
					SELECT unread,flagged,answered,recipients FROM memberships
					WHERE mailbox=$source AND uid=$original AND email=$id AND deleted=0
					""";
				cmd.Parameters["$original"].Value = match.Uid;
				cmd.Parameters["$id"].Value = match.EmailId.ToString ("N");

				using (var reader = cmd.ExecuteReader ()) {
					if (!reader.Read () || MemberFlags (reader.GetBoolean (0), false, reader.GetBoolean (1), reader.GetBoolean (2)) != match.Flags)
						throw new InvalidOperationException ("A message changed. Preview the rules again.");

					cmd.Parameters["$recipients"].Value = reader.GetValue (3);
				}

				cmd.Parameters["$unread"].Value = !plan.Flags.HasFlag (MessageFlags.Seen);
				cmd.Parameters["$flagged"].Value = plan.Flags.HasFlag (MessageFlags.Flagged);
				cmd.Parameters["$answered"].Value = plan.Flags.HasFlag (MessageFlags.Answered);

				foreach (var destination in plan.CopyTo.Prepend (plan.FolderId)) {
					if (destination == folder)
						continue;

					InsertMembership (cmd, destination);
					changed.Add (destination);
				}

				RecordRuleActivity (transaction, match.EmailId, RuleTrigger.Manual, folder, match.Flags, plan, false);

				if (keep && plan.Flags == match.Flags)
					continue;

				cmd.CommandText = keep ? "UPDATE memberships SET unread=$unread,flagged=$flagged WHERE mailbox=$source AND uid=$original" :
					"DELETE FROM memberships WHERE mailbox=$source AND uid=$original";
				cmd.ExecuteNonQuery ();
				changed.Add (folder);
			}

			cancellationToken.ThrowIfCancellationRequested ();
			transaction.Commit ();
			return changed;
		}
	}
}
