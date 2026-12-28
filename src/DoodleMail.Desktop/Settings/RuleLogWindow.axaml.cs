// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows committed local rule decisions for a receiving account or one archived message.
	/// </summary>
	internal partial class RuleLogWindow : Window
	{
		/// <summary>
		/// Identifies a message, the matching rules in execution order and the final resolved actions.
		/// </summary>
		internal sealed record ActivityRow (string Subject, string Details, string Rules, string Result);

		/// <summary>
		/// Reads a snapshot from the caller's archive without opening messages or running current rules.
		/// </summary>
		/// <remarks>
		/// An archive-wide email ID includes all copies. Null filters show every retained decision.
		/// </remarks>
		internal RuleLogWindow (LocalStore archive, AccountBook book, Guid? account, Guid? emailId)
		{
			InitializeComponent ();

			Title = emailId.HasValue ? Texts.WhyMoved : Texts.Activity;
			Opened += async (_, _) => {
				try {
					var (rows, status) = await Task.Run (() => ReadRows (archive, book, account, emailId));

					Entries.ItemsSource = rows;
					Entries.IsVisible = rows.Length > 0;
					Status.IsVisible = status.Length > 0;
					Status.Text = status;
				} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
					Status.Text = string.Format (Texts.LogError, ex.Message);
				}
			};
		}

		static (ActivityRow[] Rows, string Status) ReadRows (LocalStore archive, AccountBook book, Guid? account, Guid? emailId)
		{
			var entries = archive.ReadRuleActivity (account, emailId);

			if (entries.Length == 0)
				return ([], emailId.HasValue ? Texts.NoMessageActivity : Texts.EmptyLog);

			var choices = new RuleChoices (book, archive);
			var rows = new List<ActivityRow> ();
			Dictionary<Guid, string>? names = null;
			var status = string.Empty;

			try {
				names = archive.LoadRules ().ToDictionary (rule => rule.Id, rule => rule.Name);
			} catch (InvalidDataException ex) {
				status = string.Format (Texts.LoadError, ex.Message);
			}

			foreach (var entry in entries) {
				var owner = choices.Accounts.FirstOrDefault (item => item.Value == entry.AccountId)?.Label ?? Texts.RemovedAccount;
				var delivery = entry.Trigger == RuleTrigger.Delivery;
				var details = string.Format (Texts.LogDetails, entry.Recorded.LocalDateTime, owner, delivery ? Texts.LogDelivery : Texts.LogManual,
					choices.Folder (entry.Source));
				var matched = entry.Plan.MatchedRules.Select (id => names == null ? id.ToString () :
					names.TryGetValue (id, out var name) ? name : string.Format (Texts.RemovedRule, id));
				var rules = entry.Failed ? Texts.FilterFailed : string.Format (Texts.MatchedRules, string.Join (", ", matched));
				var result = entry.Failed ? Texts.InboxFallback : choices.Summary (entry.Source, entry.OriginalFlags, entry.Plan, delivery);

				if (entry.Plan.Verdict is { } verdict) {
					var label = RuleChoices.Classification (verdict.Classification);
					var reason = verdict.Probability is double score ? string.Format (Texts.LogProbability, label, score) :
						string.Format (Texts.LogVerdict, label);

					rules = entry.Plan.MatchedRules.IsEmpty ? reason : reason + Environment.NewLine + rules;
				}

				rows.Add (new ActivityRow (string.IsNullOrWhiteSpace (entry.Subject) ? Localization.Outbox.NoSubject : entry.Subject, details, rules, result));
			}

			return (rows.ToArray (), status);
		}

		void OnClose (object? sender, RoutedEventArgs e) => Close ();
	}
}
