// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		/// <summary>
		/// Shows one rule in execution order, including its account scope and current destination names.
		/// </summary>
		internal sealed record RuleRow (MailRule Rule, string Scope, string Summary);

		readonly HashSet<long> ruleChanges = [];
		List<MailRule> rules = [];
		RuleChoices? ruleChoices;
		IPointer? rulePointer;
		int dragFrom;

		/// <summary>
		/// Gets local folders affected by explicit manual runs, not previews or definition changes.
		/// </summary>
		internal IReadOnlySet<long> RuleChanges => ruleChanges;

		Guid? SelectedScope => (RuleScope.SelectedItem as RuleChoice<Guid?>)?.Value;

		void LoadRulesPage ()
		{
			if (RulesNav.IsChecked != true)
				return;

			RuleControls.IsEnabled = false;
			RuleError.Text = string.Empty;

			try {
				var scope = SelectedScope;

				rules = archive.LoadRules ().ToList ();
				ruleChoices = new RuleChoices (book, archive);
				RuleScope.ItemsSource = ruleChoices.Accounts;
				RuleScope.SelectedItem = ruleChoices.Accounts.FirstOrDefault (item => item.Value == scope) ?? ruleChoices.Accounts[0];
				RuleControls.IsEnabled = true;
				ShowRules ();
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				RuleError.Text = string.Format (Texts.LoadError, ex.Message);
			}
		}

		void OnRuleScopeChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (RuleControls.IsEnabled && ruleChoices != null)
				ShowRules ();
		}

		void ShowRules (Guid? select = null)
		{
			var choices = ruleChoices!;
			var scope = SelectedScope;
			var rows = new List<RuleRow> ();

			foreach (var rule in rules) {
				if (scope != null && rule.AccountId != null && rule.AccountId != scope)
					continue;

				var owner = choices.Accounts.FirstOrDefault (item => item.Value == rule.AccountId)?.Label ?? Texts.MissingAccount;
				var triggers = rule.Triggers == RuleTrigger.Delivery ? Texts.Delivery : rule.Triggers == RuleTrigger.Manual ? Texts.Manual : Texts.Both;

				rows.Add (new RuleRow (rule, string.Format (Texts.ScopeAndTriggers, owner, triggers), choices.Summary (rule.Actions, rule.StopProcessing)));
			}

			RuleList.ItemsSource = rows;
			RuleList.SelectedItem = rows.Find (row => row.Rule.Id == select) ?? rows.FirstOrDefault ();
			RuleList.IsVisible = rows.Count > 0;
			EmptyRules.IsVisible = rows.Count == 0;
			EmptyRules.Text = choices.Accounts.Length > 1 ? Texts.Empty : Texts.NoAccounts;
			RunRules.IsEnabled = rows.Any (row => row.Rule.Enabled && row.Rule.Triggers.HasFlag (RuleTrigger.Manual));
			UpdateRuleButtons ();
		}

		void OnRuleSelected (object? sender, SelectionChangedEventArgs e) => UpdateRuleButtons ();

		void UpdateRuleButtons ()
		{
			int index = RuleList.SelectedIndex;

			EditRule.IsEnabled = DuplicateRule.IsEnabled = DeleteRule.IsEnabled = index >= 0;
			RuleTop.IsEnabled = RuleUp.IsEnabled = index > 0;
			RuleBottom.IsEnabled = RuleDown.IsEnabled = index >= 0 && index < RuleList.ItemCount - 1;
		}

		void SaveRules (List<MailRule> updated, Guid? select)
		{
			try {
				archive.SaveRules (updated);
				rules = updated;
				RuleError.Text = string.Empty;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				RuleError.Text = string.Format (Texts.SaveError, ex.Message);
			}

			ShowRules (select);
		}

		async void OnEditRule (object? sender, RoutedEventArgs e)
		{
			var original = (RuleList.SelectedItem as RuleRow)?.Rule;
			var source = sender == AddRule ? null : original;

			if (sender == DuplicateRule && source != null)
				source = source with { Id = Guid.NewGuid (), Name = string.Format (Texts.CopyName, source.Name), Enabled = false };

			try {
				var editor = new MailRuleWindow (archive, book, ruleChoices!, source, SelectedScope);

				if (await editor.ShowDialog<MailRule?> (this) is not { } result)
					return;

				var updated = rules.ToList ();

				if (sender == EditRule && original != null)
					updated[updated.IndexOf (original)] = result;
				else if (sender == DuplicateRule && original != null)
					updated.Insert (updated.IndexOf (original) + 1, result);
				else
					updated.Add (result);

				if (SelectedScope != null && result.AccountId != null && SelectedScope != result.AccountId)
					RuleScope.SelectedIndex = 0;

				SaveRules (updated, result.Id);
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				RuleError.Text = string.Format (Texts.LoadError, ex.Message);
			}
		}

		void OnToggleRule (object? sender, RoutedEventArgs e)
		{
			if (sender is not ToggleSwitch { DataContext: RuleRow row } toggle)
				return;

			var updated = rules.ToList ();

			updated[updated.IndexOf (row.Rule)] = row.Rule with { Enabled = toggle.IsChecked == true };
			SaveRules (updated, row.Rule.Id);
		}

		async void OnDeleteRule (object? sender, RoutedEventArgs e)
		{
			if (RuleList.SelectedItem is not RuleRow row || await MessageBox.ShowAsync (this, string.Format (Texts.ConfirmDelete, row.Rule.Name),
				Texts.Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			var updated = rules.ToList ();

			updated.Remove (row.Rule);
			SaveRules (updated, null);
		}

		void MoveRule (int from, int to)
		{
			if (from < 0 || to < 0 || from == to || to >= RuleList.ItemCount)
				return;

			var rows = RuleList.Items.Cast<RuleRow> ().Select (row => row.Rule).ToList ();
			var moved = rows[from];
			var visible = rows.Select (rule => rule.Id).ToHashSet ();
			int index = 0;

			rows.RemoveAt (from);
			rows.Insert (to, moved);

			// When filtered, leave the slots of hidden accounts untouched.
			SaveRules (rules.Select (rule => visible.Contains (rule.Id) ? rows[index++] : rule).ToList (), moved.Id);
			RuleList.ScrollIntoView (RuleList.SelectedIndex);
		}

		void OnMoveRule (object? sender, RoutedEventArgs e)
		{
			int index = RuleList.SelectedIndex;

			MoveRule (index, sender == RuleTop ? 0 : sender == RuleBottom ? RuleList.ItemCount - 1 : index + (sender == RuleUp ? -1 : 1));
		}

		void OnRuleKey (object? sender, KeyEventArgs e)
		{
			if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End))
				return;

			e.Handled = true;
			OnMoveRule (e.Key switch { Key.Up => RuleUp, Key.Down => RuleDown, Key.Home => RuleTop, _ => RuleBottom }, e);
			RuleList.Focus ();
		}

		void OnRulePress (object? sender, PointerPressedEventArgs e)
		{
			if (sender is not Border { DataContext: RuleRow row } handle || !e.GetCurrentPoint (handle).Properties.IsLeftButtonPressed)
				return;

			RuleList.SelectedItem = row;
			dragFrom = RuleList.SelectedIndex;
			rulePointer = e.Pointer;
			e.Pointer.Capture (handle);
			e.Handled = true;
		}

		void OnRuleMove (object? sender, PointerEventArgs e)
		{
			if (rulePointer != e.Pointer)
				return;

			var point = e.GetPosition (RuleList);
			var target = (RuleList.InputHitTest (point) as Visual)?.FindAncestorOfType<ListBoxItem> (true);

			RuleList.SelectedIndex = target != null ? RuleList.IndexFromContainer (target) : dragFrom;
			e.Handled = true;
		}

		void OnRuleRelease (object? sender, PointerReleasedEventArgs e)
		{
			if (rulePointer != e.Pointer)
				return;

			int to = RuleList.SelectedIndex;

			e.Pointer.Capture (null);
			e.Handled = true;
			MoveRule (dragFrom, to);
		}

		void OnRuleCaptureLost (object? sender, PointerCaptureLostEventArgs e)
		{
			if (rulePointer == e.Pointer)
				rulePointer = null;
		}

		async void OnRunRules (object? sender, RoutedEventArgs e)
		{
			var dialog = new RuleRunWindow (archive, book, ruleChoices!, SelectedScope);

			if (await dialog.ShowDialog<IReadOnlySet<long>?> (this) is { } changed)
				ruleChanges.UnionWith (changed);
		}

		async void OnViewRuleLog (object? sender, RoutedEventArgs e)
		{
			var dialog = new RuleLogWindow (archive, book, SelectedScope, null);

			await dialog.ShowDialog (this);
		}
	}
}
