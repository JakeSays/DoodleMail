// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		void LoadJunkPage ()
		{
			if (JunkNav.IsChecked != true)
				return;

			var selected = (JunkAccount.SelectedItem as RuleChoice<Guid?>)?.Value;

			JunkControls.IsVisible = JunkAccount.IsVisible = false;
			TrainingCounts.Text = string.Empty;

			try {
				var accounts = new RuleChoices (book, archive).Accounts[1..];
				var counts = archive.GetJunkTrainingCounts ();

				TrainingCounts.Text = string.Format (Texts.TrainingCounts, counts.Junk, counts.NotJunk);
				JunkAccount.ItemsSource = accounts;
				JunkAccount.SelectedItem = accounts.FirstOrDefault (item => item.Value == selected) ?? accounts.FirstOrDefault ();
				JunkAccount.IsVisible = accounts.Length > 0;
				ShowJunkAccount ();
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				JunkStatus.Text = string.Format (Texts.JunkLoadError, ex.Message);
			}
		}

		void OnJunkAccountChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (JunkAccount.IsVisible)
				ShowJunkAccount ();
		}

		void ShowJunkAccount ()
		{
			JunkControls.IsVisible = false;

			if (JunkAccount.SelectedItem is not RuleChoice<Guid?> { Value: Guid account }) {
				JunkStatus.Text = Texts.NoAccounts;
				return;
			}

			try {
				var settings = archive.GetJunkSettings (account);

				EnableJunk.IsChecked = settings.Enabled;
				RunRulesOnJunk.IsChecked = settings.RunRulesOnJunk;
				TrustedSenders.Text = string.Join (Environment.NewLine, settings.Trusted);
				BlockedSenders.Text = string.Join (Environment.NewLine, settings.Blocked);
				JunkStatus.Text = string.Empty;
				JunkControls.IsVisible = true;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				JunkStatus.Text = string.Format (Texts.JunkLoadError, ex.Message);
			}
		}

		static string[] SenderList (string? input) => (input ?? string.Empty)
			.Split (['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Distinct (StringComparer.OrdinalIgnoreCase).ToArray ();

		void OnSaveJunk (object? sender, RoutedEventArgs e)
		{
			if (JunkAccount.SelectedItem is not RuleChoice<Guid?> { Value: Guid account })
				return;

			try {
				archive.SaveJunkSettings (account, new JunkSettings {
					Enabled = EnableJunk.IsChecked == true,
					RunRulesOnJunk = RunRulesOnJunk.IsChecked == true,
					Trusted = SenderList (TrustedSenders.Text),
					Blocked = SenderList (BlockedSenders.Text)
				});
				JunkStatus.Text = Texts.JunkSaved;
			} catch (ArgumentException) {
				JunkStatus.Text = Texts.InvalidSenders;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				JunkStatus.Text = string.Format (Texts.JunkSaveError, ex.Message);
			}
		}
	}
}
