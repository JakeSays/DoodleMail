// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits a private rule draft. Testing does not save the draft or change any message.
	/// </summary>
	internal partial class MailRuleWindow : Window
	{
		readonly LocalStore archive;
		readonly AccountBook book;
		readonly RuleChoices choices;
		readonly Guid id;

		/// <summary>
		/// Opens an existing definition or a new rule in the current scope.
		/// </summary>
		/// <remarks>
		/// Missing destinations and accounts must be replaced explicitly, never defaulted to Inbox or all accounts.
		/// </remarks>
		internal MailRuleWindow (LocalStore archive, AccountBook book, RuleChoices choices, MailRule? rule, Guid? scope)
		{
			InitializeComponent ();

			this.archive = archive;
			this.book = book;
			this.choices = choices;
			id = rule?.Id ?? Guid.NewGuid ();

			var account = rule == null ? scope : rule.AccountId;
			var actions = rule?.Actions ?? new RuleActions ();

			Title = rule == null ? Texts.Add : Texts.Edit;
			RuleName.Text = rule?.Name;
			Scope.ItemsSource = choices.Accounts;
			Scope.SelectedItem = choices.Accounts.FirstOrDefault (item => item.Value == account);
			EnabledRule.IsChecked = rule?.Enabled ?? true;
			Delivery.IsChecked = rule?.Triggers.HasFlag (RuleTrigger.Delivery) ?? true;
			Manual.IsChecked = rule?.Triggers.HasFlag (RuleTrigger.Manual) ?? true;
			Conditions.Content = new ConditionGroup (this, rule?.When);
			HasExceptions.IsChecked = rule?.Except != null;
			Exceptions.Content = new ConditionGroup (this, rule?.Except);

			Move.IsChecked = actions.MoveTo.HasValue;
			SetFolder (MoveFolder, actions.MoveTo);

			foreach (var copy in actions.CopyTo)
				AddCopy (copy);

			ReadState.SelectedIndex = actions.MarkRead == null ? 0 : actions.MarkRead.Value ? 1 : 2;
			FlagState.SelectedIndex = actions.Flag == null ? 0 : actions.Flag.Value ? 1 : 2;
			Suppress.IsChecked = actions.SuppressNotification;
			Stop.IsChecked = rule?.StopProcessing ?? false;
			Move.IsCheckedChanged += (_, _) => {
				Stop.IsChecked = Move.IsChecked;
				UpdateMissingFolders ();
			};
			Opened += (_, _) => RuleName.Focus ();
		}

		void SetFolder (ComboBox picker, long? folder)
		{
			picker.ItemsSource = choices.Folders;
			picker.SelectedItem = choices.Folders.FirstOrDefault (item => item.Value == folder);

			if (folder.HasValue && picker.SelectedItem == null) {
				picker.Tag = folder.Value;
				picker.PlaceholderText = choices.Folder (folder.Value);
				picker.SelectionChanged += (_, _) => UpdateMissingFolders ();
				Missing.IsVisible = true;
			}
		}

		IEnumerable<ComboBox> CopyFolders => Copies.Children.OfType<Grid> ().SelectMany (row => row.Children.OfType<ComboBox> ());

		void UpdateMissingFolders ()
		{
			Missing.IsVisible = (Move.IsChecked == true && MoveFolder.SelectedItem == null && MoveFolder.Tag != null) ||
				CopyFolders.Any (picker => picker.SelectedItem == null && picker.Tag != null);
		}

		static Button RemoveButton (string label)
		{
			var remove = new Button { Content = Localization.Contacts.Remove };

			AutomationProperties.SetName (remove, label);
			return remove;
		}

		void AddCopy (long? folder)
		{
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("Auto,*,Auto"), ColumnSpacing = 8 };
			var picker = new ComboBox { PlaceholderText = Localization.Folders.ChooseADestinationFolder };
			var remove = RemoveButton (Texts.RemoveCopy);

			SetFolder (picker, folder);
			Grid.SetColumn (picker, 1);
			Grid.SetColumn (remove, 2);
			row.Children.Add (new Label { Content = Texts.Copy, Target = picker });
			row.Children.Add (picker);
			row.Children.Add (remove);
			remove.Click += (_, _) => {
				Copies.Children.Remove (row);
				UpdateMissingFolders ();
			};
			Copies.Children.Add (row);
		}

		void OnAddCopy (object? sender, RoutedEventArgs e) => AddCopy (null);

		static long Destination (ComboBox picker) => picker.SelectedItem is RuleChoice<long> selected ?
			selected.Value : throw new InvalidOperationException (Localization.Folders.ChooseADestinationFolder);

		static bool? Change (ComboBox picker) => picker.SelectedIndex == 0 ? null : picker.SelectedIndex == 1;

		MailRule? ReadRule ()
		{
			Error.Text = string.Empty;

			try {
				var triggers = (Delivery.IsChecked == true ? RuleTrigger.Delivery : 0) | (Manual.IsChecked == true ? RuleTrigger.Manual : 0);
				var copies = CopyFolders.Select (Destination).Distinct ();
				var actions = new RuleActions (Move.IsChecked == true ? Destination (MoveFolder) : null, Change (ReadState), Change (FlagState),
					Suppress.IsChecked == true) { CopyTo = [.. copies] };

				if (string.IsNullOrWhiteSpace (RuleName.Text))
					throw new InvalidOperationException (Texts.EnterName);

				if (Scope.SelectedItem is not RuleChoice<Guid?> scope)
					throw new InvalidOperationException (Texts.MissingAccount);

				if (triggers == 0)
					throw new InvalidOperationException (Texts.SelectTrigger);

				if (actions.MoveTo == null && actions.CopyTo.IsEmpty && actions.MarkRead == null && actions.Flag == null &&
					!actions.SuppressNotification && Stop.IsChecked != true)
					throw new InvalidOperationException (Texts.SelectAction);

				var rule = new MailRule (id, RuleName.Text.Trim (), ((ConditionGroup) Conditions.Content!).Read (), actions) {
					AccountId = scope.Value, Enabled = EnabledRule.IsChecked == true, Triggers = triggers,
					Except = HasExceptions.IsChecked == true ? ((ConditionGroup) Exceptions.Content!).Read () : null,
					StopProcessing = Stop.IsChecked == true
				};

				_ = new RuleEngine ([rule]);

				return rule;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				Error.Text = string.Format (Texts.InvalidRule, ex.Message);
				return null;
			}
		}

		async void OnTest (object? sender, RoutedEventArgs e)
		{
			if (ReadRule () is { } draft) {
				var dialog = new RuleRunWindow (archive, book, choices, draft.AccountId, draft);

				await dialog.ShowDialog (this);
			}
		}

		void OnSave (object? sender, RoutedEventArgs e)
		{
			if (ReadRule () is { } rule)
				Close (rule);
		}

		void OnCancel (object? sender, RoutedEventArgs e) => Close ();
	}
}
