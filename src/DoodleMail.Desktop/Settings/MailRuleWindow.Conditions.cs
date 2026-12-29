// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using DoodleMail.Storage;
using MailKit;
using MimeKit;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	internal partial class MailRuleWindow
	{
		/// <summary>
		/// Seeds an unsaved rule from local search criteria without inferring a receiving account from the folder.
		/// </summary>
		internal static MailRuleWindow FromSearch (LocalStore archive, AccountBook book, RuleCondition condition)
		{
			var editor = new MailRuleWindow (archive, book, new RuleChoices (book, archive), null, null);

			editor.Conditions.Content = new ConditionGroup (editor, condition);
			editor.SearchHint.IsVisible = true;

			return editor;
		}

		/// <summary>
		/// Opens a new draft for an archived message, preferring a valid mailing list over the author.
		/// </summary>
		/// <remarks>
		/// The caller owns the archive and displays the returned editor. Only the headers are read.
		/// The archive-wide email ID identifies the receiving account across moves and copies.
		/// Mail without a linked POP3 receipt defaults to all accounts, regardless of visible recipients.
		/// </remarks>
		internal static async Task<MailRuleWindow> FromMessageAsync (LocalStore archive, AccountBook book, Guid emailId, CancellationToken cancellationToken)
		{
			var (scope, suggestions) = await Task.Run (() => {
				using var stream = archive.OpenMessage (emailId);
				var headers = HeaderList.Load (stream, cancellationToken);

				return (archive.GetReceivingAccount (emailId), MessageConditionsFor (headers).DistinctBy (item => item.Value).ToArray ());
			}, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();

			var editor = new MailRuleWindow (archive, book, new RuleChoices (book, archive), null, scope);

			if (suggestions.Length > 0)
				editor.SuggestConditions (suggestions);

			return editor;
		}

		void SuggestConditions (RuleChoice<RuleCondition.Text>[] suggestions)
		{
			var group = (ConditionGroup) Conditions.Content!;
			var name = suggestions[0].Label;

			RuleName.Text = name;
			group.SetFirst (suggestions[0].Value);
			MessageConditions.ItemsSource = suggestions;
			MessageConditions.IsVisible = suggestions.Length > 1;
			MessageConditions.SelectionChanged += (_, _) => {
				if (MessageConditions.SelectedItem is not RuleChoice<RuleCondition.Text> selected)
					return;

				if (RuleName.Text == name)
					RuleName.Text = selected.Label;

				name = selected.Label;
				group.SetFirst (selected.Value);
				MessageConditions.SelectedIndex = -1;
			};
		}

		static IEnumerable<RuleChoice<RuleCondition.Text>> MessageConditionsFor (HeaderList headers)
		{
			foreach (var header in headers) {
				if (header.Id == HeaderId.ListId && MailingListId.FromHeader (header.Value) is { } id)
					yield return new RuleChoice<RuleCondition.Text> (new RuleCondition.Text (RuleField.ListId, RuleComparison.Is, id),
						string.Format (Texts.ListRule, id));
			}

			foreach (var field in new[] { HeaderId.From, HeaderId.Sender, HeaderId.To, HeaderId.Cc }) {
				foreach (var header in headers) {
					if (header.Id != field || !InternetAddressList.TryParse (header.RawValue, out var addresses))
						continue;

					foreach (var mailbox in addresses.Mailboxes) {
						if (mailbox.Domain.Length == 0)
							continue;

						bool recipient = field is HeaderId.To or HeaderId.Cc;
						var target = recipient ? RuleField.ToOrCc : field == HeaderId.From ? RuleField.From : RuleField.Sender;
						var label = recipient ? Texts.RecipientRule : field == HeaderId.From ? Texts.FromRule : Texts.SenderRule;

						yield return new RuleChoice<RuleCondition.Text> (new RuleCondition.Text (target, RuleComparison.Is, mailbox.Address),
							string.Format (label, mailbox.Address));

						if (!recipient && Uri.CheckHostName (mailbox.Domain) == UriHostNameType.Dns) {
							yield return new RuleChoice<RuleCondition.Text> (new RuleCondition.Text (target, RuleComparison.DomainIs, mailbox.Domain),
								string.Format (field == HeaderId.From ? Texts.FromDomainRule : Texts.SenderDomainRule, mailbox.Domain));
						}
					}
				}
			}

			if (headers[HeaderId.Subject] is { } subject && !string.IsNullOrWhiteSpace (subject)) {
				yield return new RuleChoice<RuleCondition.Text> (new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains, subject),
					string.Format (Texts.SubjectRule, subject));
			}
		}

		static RuleCondition Unwrap (RuleCondition condition, out bool negated)
		{
			negated = false;

			while (condition is RuleCondition.Not not) {
				negated = !negated;
				condition = not.Operand;
			}

			return condition;
		}

		sealed class ConditionGroup : StackPanel
		{
			readonly MailRuleWindow dialog;
			readonly StackPanel rows = new StackPanel { Spacing = 6 };
			readonly CheckBox negate = new CheckBox { Content = Localization.Folders.NegateGroup };
			readonly ComboBox match = new ComboBox { ItemsSource = new[] { Texts.MatchAll, Texts.MatchAny } };
			readonly bool explicitGroup;

			/// <summary>
			/// Builds a condition or exception tree, keeping subgroups independent of search syntax.
			/// </summary>
			internal ConditionGroup (MailRuleWindow dialog, RuleCondition? initial, ConditionGroup? parent = null)
			{
				var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
				var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
				var add = new Button { Classes = { "MailAction", "add-condition" }, Content = Localization.Folders.AddCondition };
				var group = new Button { Classes = { "MailAction", "add-group" }, Content = Localization.Folders.AddGroup };

				this.dialog = dialog;
				explicitGroup = parent != null;
				Spacing = 6;
				AutomationProperties.SetName (match, Localization.Folders.MatchConditionsInThisGroup);
				match.SelectedIndex = 0;
				header.Children.Add (match);
				header.Children.Add (negate);

				if (parent != null) {
					var remove = RemoveButton (Texts.RemoveGroup);

					Margin = new Thickness (16, 4, 0, 4);
					remove.Click += (_, _) => parent.rows.Children.Remove (this);
					header.Children.Add (remove);
				}

				if (initial != null && Unwrap (initial, out var negated) is RuleCondition.Group existing) {
					explicitGroup = true;
					match.SelectedIndex = existing.MatchAny ? 1 : 0;
					negate.IsChecked = negated;

					foreach (var child in existing.Children)
						Add (child);
				} else {
					Add (initial);
				}

				add.Click += (_, _) => Add (null);
				group.Click += (_, _) => rows.Children.Add (new ConditionGroup (dialog, null, this));
				buttons.Children.Add (add);
				buttons.Children.Add (group);
				Children.Add (header);
				Children.Add (rows);
				Children.Add (buttons);
			}

			void Add (RuleCondition? initial)
			{
				if (initial != null && Unwrap (initial, out _) is RuleCondition.Group) {
					rows.Children.Add (new ConditionGroup (dialog, initial, this));
					return;
				}

				rows.Children.Add (CreateRow (initial));
			}

			ConditionRow CreateRow (RuleCondition? initial)
			{
				var row = new ConditionRow (dialog, initial);
				var remove = RemoveButton (Texts.RemoveCondition);

				remove.Click += (_, _) => rows.Children.Remove (row);
				row.Children.Add (remove);

				return row;
			}

			/// <summary>
			/// Replaces the first predicate without discarding additional conditions or a leading subgroup.
			/// </summary>
			internal void SetFirst (RuleCondition.Text condition)
			{
				if (rows.Children.FirstOrDefault () is ConditionRow)
					rows.Children.RemoveAt (0);

				rows.Children.Insert (0, CreateRow (condition));
			}

			/// <summary>
			/// Reads a nonempty group. Only an explicit all-messages condition can match unconditionally.
			/// </summary>
			internal RuleCondition Read ()
			{
				if (rows.Children.Count == 0)
					throw new InvalidOperationException (Texts.EmptyGroup);

				var children = rows.Children.Select (row => row is ConditionGroup group ? group.Read () : ((ConditionRow) row).Read ()).ToArray ();
				var condition = children.Length == 1 && !explicitGroup && match.SelectedIndex == 0 && negate.IsChecked != true ?
					children[0] : new RuleCondition.Group (match.SelectedIndex == 1, [.. children]);

				return negate.IsChecked == true ? new RuleCondition.Not (condition) : condition;
			}
		}

		sealed class ConditionRow : StackPanel
		{
			readonly CheckBox negate = new CheckBox { Content = Texts.Not };
			readonly ComboBox field = new ComboBox ();
			readonly StackPanel values = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
			readonly MailRuleWindow dialog;
			Func<RuleCondition> read;

			/// <summary>
			/// Initializes a typed field picker and the controls appropriate to the selected condition.
			/// </summary>
			internal ConditionRow (MailRuleWindow dialog, RuleCondition? initial)
			{
				var condition = Unwrap (initial ?? new RuleCondition.Text (RuleField.Subject, RuleComparison.Contains), out var negated);
				var fields = Fields ();

				this.dialog = dialog;
				Orientation = Orientation.Horizontal;
				Spacing = 6;
				negate.IsChecked = negated;
				AutomationProperties.SetName (field, Texts.Field);
				field.ItemsSource = fields;
				field.SelectedItem = fields.First (item => SameField (item.Value, condition));
				Children.Add (negate);
				Children.Add (field);
				Children.Add (values);
				read = Configure (condition);
				field.SelectionChanged += (_, _) => {
					if (field.SelectedItem is not RuleChoice<RuleCondition> selected)
						return;

					values.Children.Clear ();

					try {
						read = Configure (selected.Value);
					} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
						dialog.Error.Text = string.Format (Texts.LoadError, ex.Message);
						read = () => throw new InvalidOperationException (Texts.MissingContact);
					}
				};
			}

			static bool SameField (RuleCondition left, RuleCondition right) => (left, right) switch {
				(RuleCondition.Text a, RuleCondition.Text b) => a.Field == b.Field,
				(RuleCondition.Date a, RuleCondition.Date b) => a.Sent == b.Sent,
				(RuleCondition.HasFlag a, RuleCondition.HasFlag b) => a.Flag == b.Flag,
				_ => left.GetType () == right.GetType ()
			};

			static RuleChoice<RuleCondition> TextField (RuleField field, string label) =>
				new RuleChoice<RuleCondition> (new RuleCondition.Text (field, RuleComparison.Contains), label);

			static RuleChoice<RuleCondition>[] Fields () => [
				new RuleChoice<RuleCondition> (new RuleCondition.AllMessages (), Texts.AllMessages),
				TextField (RuleField.From, Localization.MessageList.From),
				TextField (RuleField.Sender, Texts.Sender),
				TextField (RuleField.ReplyTo, Texts.ReplyTo),
				TextField (RuleField.To, Localization.MessageList.To),
				TextField (RuleField.Cc, Texts.Cc),
				TextField (RuleField.ToOrCc, Texts.ToOrCc),
				new RuleChoice<RuleCondition> (new RuleCondition.AddressedToMe (), Texts.AddressedToMe),
				TextField (RuleField.Subject, Localization.MessageList.Subject),
				TextField (RuleField.Body, Texts.Body),
				TextField (RuleField.SubjectOrBody, Texts.SubjectOrBody),
				TextField (RuleField.Header, Texts.Header),
				TextField (RuleField.ListId, Texts.ListId),
				new RuleChoice<RuleCondition> (new RuleCondition.HasAttachments (), Localization.Folders.HasAttachments),
				TextField (RuleField.AttachmentName, Texts.AttachmentName),
				TextField (RuleField.Extension, Texts.Extension),
				TextField (RuleField.MimeType, Texts.MimeType),
				new RuleChoice<RuleCondition> (new RuleCondition.Signed (), Texts.Signed),
				new RuleChoice<RuleCondition> (new RuleCondition.Encrypted (), Texts.Encrypted),
				new RuleChoice<RuleCondition> (new RuleCondition.Size (null, null), Texts.Size),
				new RuleChoice<RuleCondition> (new RuleCondition.Age (null, null), Texts.Age),
				new RuleChoice<RuleCondition> (new RuleCondition.Date (true, null, null), Texts.SentDate),
				new RuleChoice<RuleCondition> (new RuleCondition.Date (false, null, null), Texts.ReceivedDate),
				new RuleChoice<RuleCondition> (new RuleCondition.Importance (0), Localization.MessageList.Importance),
				new RuleChoice<RuleCondition> (new RuleCondition.HasFlag (MessageFlags.Seen), Texts.Read),
				new RuleChoice<RuleCondition> (new RuleCondition.HasFlag (MessageFlags.Flagged), Localization.MessageList.Flagged),
				new RuleChoice<RuleCondition> (new RuleCondition.HasFlag (MessageFlags.Answered), Texts.Answered),
				new RuleChoice<RuleCondition> (new RuleCondition.Account (Guid.Empty), Texts.Scope),
				new RuleChoice<RuleCondition> (new RuleCondition.Contact (Guid.Empty), Texts.Contact),
				new RuleChoice<RuleCondition> (new RuleCondition.Classification (JunkClassification.Junk), Texts.Classification),
				new RuleChoice<RuleCondition> (new RuleCondition.JunkProbability (null, null), Texts.Probability)
			];

			TextBox Input (string name, string? text, int width = 138)
			{
				var input = new TextBox { Text = text, PlaceholderText = name, Width = width };

				AutomationProperties.SetName (input, name);
				values.Children.Add (input);

				return input;
			}

			CalendarDatePicker DateInput (string name, DateOnly? date)
			{
				var input = new CalendarDatePicker { SelectedDate = date?.ToDateTime (TimeOnly.MinValue), PlaceholderText = name, Width = 170 };

				AutomationProperties.SetName (input, name);
				values.Children.Add (input);

				return input;
			}

			ComboBox Picker<T> (string name, RuleChoice<T>[] options, T selected, string? missing = null)
			{
				var picker = new ComboBox { ItemsSource = options, PlaceholderText = missing, MaxWidth = 320 };

				AutomationProperties.SetName (picker, name);
				picker.SelectedItem = options.FirstOrDefault (item => EqualityComparer<T>.Default.Equals (item.Value, selected));
				values.Children.Add (picker);

				return picker;
			}

			Func<RuleCondition> Configure (RuleCondition condition)
			{
				switch (condition) {
				case RuleCondition.Text text:
					return ConfigureText (text);
				case RuleCondition.Size size:
					var minimum = Input (Texts.Minimum, size.Minimum?.ToString ());
					var maximum = Input (Texts.Maximum, size.Maximum?.ToString ());
					return () => new RuleCondition.Size (string.IsNullOrWhiteSpace (minimum.Text) ? null : long.Parse (minimum.Text),
						string.IsNullOrWhiteSpace (maximum.Text) ? null : long.Parse (maximum.Text));
				case RuleCondition.Age age:
					var youngest = Input (Texts.Minimum, Days (age.Minimum));
					var oldest = Input (Texts.Maximum, Days (age.Maximum));
					return () => new RuleCondition.Age (Duration (youngest.Text), Duration (oldest.Text));
				case RuleCondition.Date date:
					var first = DateInput (Texts.OnOrAfter, date.First);
					var last = DateInput (Texts.OnOrBefore, date.Last);
					return () => new RuleCondition.Date (date.Sent, first.SelectedDate is DateTime start ? DateOnly.FromDateTime (start) : null,
						last.SelectedDate is DateTime end ? DateOnly.FromDateTime (end) : null);
				case RuleCondition.Importance importance:
					var priority = Picker (Localization.MessageList.Importance, [new RuleChoice<int> (-1, Texts.Low),
						new RuleChoice<int> (0, Texts.Normal), new RuleChoice<int> (1, Texts.High)], importance.Value);
					return () => new RuleCondition.Importance (((RuleChoice<int>) priority.SelectedItem!).Value);
				case RuleCondition.Classification classification:
					var options = Enum.GetValues<JunkClassification> ().Select (value =>
						new RuleChoice<JunkClassification> (value, RuleChoices.Classification (value))).ToArray ();
					var verdict = Picker (Texts.Classification, options, classification.Value);
					return () => new RuleCondition.Classification (((RuleChoice<JunkClassification>) verdict.SelectedItem!).Value);
				case RuleCondition.JunkProbability probability:
					var low = Input (Texts.Minimum, probability.Minimum?.ToString ());
					var high = Input (Texts.Maximum, probability.Maximum?.ToString ());
					return () => new RuleCondition.JunkProbability (string.IsNullOrWhiteSpace (low.Text) ? null : int.Parse (low.Text),
						string.IsNullOrWhiteSpace (high.Text) ? null : int.Parse (high.Text));
				case RuleCondition.Account account:
					var profiles = Picker (Texts.Scope, dialog.choices.Accounts[1..], (Guid?) account.Id,
						account.Id == Guid.Empty ? Texts.Scope : Texts.MissingAccount);
					return () => profiles.SelectedItem is RuleChoice<Guid?> { Value: Guid id } ? new RuleCondition.Account (id) :
						throw new InvalidOperationException (Texts.MissingAccount);
				case RuleCondition.Contact contact:
					var groups = Picker (Texts.Contact, dialog.choices.Contacts (), contact, Texts.MissingContact);
					return () => (groups.SelectedItem as RuleChoice<RuleCondition.Contact>)?.Value ?? throw new InvalidOperationException (Texts.MissingContact);
				default:
					return () => condition;
				}
			}

			static string? Days (TimeSpan? value) => (value?.Ticks / (decimal) TimeSpan.TicksPerDay)?.ToString ();

			static TimeSpan? Duration (string? value) => string.IsNullOrWhiteSpace (value) ? null :
				TimeSpan.FromTicks (decimal.ToInt64 (decimal.Round (decimal.Parse (value) * TimeSpan.TicksPerDay)));

			Func<RuleCondition> ConfigureText (RuleCondition.Text text)
			{
				var header = text.Field == RuleField.Header ? Input (Texts.HeaderName, text.HeaderName) : null;
				var options = new List<RuleChoice<RuleComparison>> {
					new RuleChoice<RuleComparison> (RuleComparison.Is, Texts.Is),
					new RuleChoice<RuleComparison> (RuleComparison.Contains, Texts.Contains),
					new RuleChoice<RuleComparison> (RuleComparison.StartsWith, Texts.StartsWith),
					new RuleChoice<RuleComparison> (RuleComparison.EndsWith, Texts.EndsWith),
					new RuleChoice<RuleComparison> (RuleComparison.Wildcard, Texts.Wildcard),
					new RuleChoice<RuleComparison> (RuleComparison.Regex, Texts.Regex),
					new RuleChoice<RuleComparison> (RuleComparison.Exists, Texts.Exists)
				};

				if (text.Field is RuleField.From or RuleField.Sender or RuleField.ReplyTo or RuleField.To or RuleField.Cc or RuleField.ToOrCc)
					options.Insert (1, new RuleChoice<RuleComparison> (RuleComparison.DomainIs, Texts.DomainIs));

				var comparison = Picker (Texts.Comparison, options.ToArray (), text.Comparison);
				var input = Input (Texts.Value, text.Value, 200);

				input.IsVisible = text.Comparison != RuleComparison.Exists;
				comparison.SelectionChanged += (_, _) => input.IsVisible = comparison.SelectedItem is not RuleChoice<RuleComparison> { Value: RuleComparison.Exists };

				return () => {
					var operation = ((RuleChoice<RuleComparison>) comparison.SelectedItem!).Value;
					var value = operation == RuleComparison.Exists ? string.Empty : input.Text ?? string.Empty;

					if (header != null && string.IsNullOrWhiteSpace (header.Text))
						throw new InvalidOperationException (Texts.EnterHeader);

					if (operation != RuleComparison.Exists && value.Length == 0)
						throw new InvalidOperationException (string.Format (Localization.Folders.EnterAValueForOrRemoveTheCondition, field.SelectedItem));

					return new RuleCondition.Text (text.Field, operation, value, header?.Text?.Trim ());
				};
			}

			/// <summary>
			/// Reads a single predicate, applying negation to the whole test rather than its individual values.
			/// </summary>
			internal RuleCondition Read () => negate.IsChecked == true ? new RuleCondition.Not (read ()) : read ();
		}
	}
}
