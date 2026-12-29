// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Text;
using Counts = DoodleMail.Desktop.Localization.Counts;
using Texts = DoodleMail.Desktop.Localization.Rules;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews a draft or allows selected matches of saved manual rules to be applied explicitly.
	/// </summary>
	internal partial class RuleRunWindow : Window
	{
		/// <summary>
		/// Pairs a matching membership with its localized, resolved changes.
		/// </summary>
		internal sealed record MatchRow (RuleMatch Match, string Subject, string Summary);

		readonly LocalStore archive;
		readonly AccountBook book;
		readonly RuleChoices choices;
		readonly Guid? account;
		readonly MailRule? draft;
		readonly long[]? selectedUids;
		CancellationTokenSource? operation;
		RulePreview? preview;

		/// <summary>
		/// Opens a local folder picker in the specified scope. A supplied draft disables all writes.
		/// </summary>
		internal RuleRunWindow (LocalStore archive, AccountBook book, RuleChoices choices, Guid? account, MailRule? draft = null)
		{
			InitializeComponent ();

			this.archive = archive;
			this.book = book;
			this.choices = choices;
			this.account = account;
			this.draft = draft;

			Title = draft == null ? Texts.RunNow : Texts.Test;
			Hint.Text = draft == null ? Texts.RunHint : Texts.TestHint;
			ScopeName.Text = choices.Accounts.First (item => item.Value == account).Label;
			SourceFolder.ItemsSource = choices.Folders;
			SourceFolder.SelectedItem = choices.Folders.First (item => item.Value == LocalMailbox.Inbox);
			SelectAllButton.IsVisible = ApplyButton.IsVisible = draft == null;
			SourceFolder.SelectionChanged += (_, _) => ClearPreview ();
			Matches.SelectionChanged += (_, _) => UpdateButtons ();
			Closing += OnClosing;
			UpdateButtons ();
		}

		/// <summary>
		/// Previews a snapshot of selected folder-local UIDs on opening. The source is fixed
		/// and the user must confirm which matching messages to change.
		/// </summary>
		internal RuleRunWindow (LocalStore archive, AccountBook book, RuleChoices choices, long folder, long[] uids)
			: this (archive, book, choices, null)
		{
			selectedUids = [.. uids];
			Title = Texts.RunSelection;
			Hint.Text = Texts.SelectionHint;
			SourceFolder.ItemsSource = new[] { choices.Folders.First (item => item.Value == folder) };
			SourceFolder.SelectedIndex = 0;
			UpdateButtons ();
			Opened += async (_, _) => await PreviewAsync ();
		}

		void ClearPreview ()
		{
			preview = null;
			Matches.ItemsSource = null;
			Status.Text = string.Empty;
			UpdateButtons ();
		}

		void UpdateButtons ()
		{
			int count = Matches.SelectedItems!.Count;
			bool idle = operation == null;

			SourceFolder.IsEnabled = idle && selectedUids == null;
			PreviewButton.IsEnabled = Matches.IsEnabled = idle;
			SelectAllButton.IsEnabled = idle && Matches.ItemCount > 0;
			ApplyButton.IsEnabled = idle && draft == null && preview != null && count > 0;
			ApplyButton.Content = count > 0 ? Plural.Format (nameof (Counts.RulesSelectedOther), count) : Texts.ApplySelected;
			Dismiss.Content = idle ? Localization.Common.Close : Localization.Common.Cancel;
		}

		MatchRow Describe (long source, RuleMatch match)
		{
			var summary = choices.Summary (source, match.Flags, match.Plan, draft != null);

			return new MatchRow (match, string.IsNullOrWhiteSpace (match.Subject) ? Localization.Outbox.NoSubject : match.Subject, summary);
		}

		async void OnPreview (object? sender, RoutedEventArgs e) => await PreviewAsync ();

		async Task PreviewAsync ()
		{
			if (operation != null || SourceFolder.SelectedItem is not RuleChoice<long> folder)
				return;

			using var request = new CancellationTokenSource ();

			operation = request;
			ClearPreview ();
			Status.Text = Texts.Previewing;

			try {
				preview = await Task.Run (() => selectedUids == null ? archive.PreviewRules (book, folder.Value, account, draft, request.Token) :
					archive.PreviewSelectedRules (book, folder.Value, selectedUids, request.Token));
				Matches.ItemsSource = preview.Matches.Select (match => Describe (folder.Value, match)).ToArray ();
				if (selectedUids != null)
					Matches.SelectAll ();

				Status.Text = selectedUids != null && preview.Examined == 0 ? Texts.NoSelectedMail :
					Plural.Format (nameof (Counts.RulesExaminedOther), preview.Examined) + " " +
					Plural.Format (nameof (Counts.RulesMatchedOther), preview.Matches.Length);
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				ClearPreview ();
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				Status.Text = string.Format (Texts.PreviewError, ex.Message);
			} finally {
				operation = null;
				UpdateButtons ();
			}
		}

		void OnSelectAll (object? sender, RoutedEventArgs e) => Matches.SelectAll ();

		async void OnApply (object? sender, RoutedEventArgs e)
		{
			if (operation != null || draft != null || preview is not { } pending || Matches.SelectedItems is not { Count: > 0 } selection)
				return;

			var uids = selection.Cast<MatchRow> ().Select (row => row.Match.Uid).ToArray ();
			using var request = new CancellationTokenSource ();
			IReadOnlySet<long>? changed = null;

			operation = request;
			UpdateButtons ();
			Status.Text = Texts.Applying;

			try {
				changed = await Task.Run (() => pending.Apply (uids, request.Token));
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				ClearPreview ();
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				ClearPreview ();
				Status.Text = string.Format (Texts.RunError, ex.Message);
			} finally {
				operation = null;
				UpdateButtons ();
			}

			if (changed != null)
				Close (changed);
		}

		string ReadText (Guid email, CancellationToken token)
		{
			using var file = archive.OpenMessage (email);
			using var message = MimeMessage.Load (file, MimeContentStorage.Source, token);

			return message.TextBody ?? (message.HtmlBody is string html ? new HtmlToText ().Convert (html) : Texts.UnavailableBody);
		}

		async void OnOpenMessage (object? sender, RoutedEventArgs e)
		{
			if (operation != null || sender is not Button { DataContext: MatchRow row })
				return;

			using var request = new CancellationTokenSource ();

			operation = request;
			UpdateButtons ();

			try {
				var text = await Task.Run (() => ReadText (row.Match.EmailId, request.Token));
				var viewer = new Window {
					Title = row.Subject, Width = 680, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner,
					Content = new ScrollViewer { Margin = new Thickness (16), Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap } }
				};

				if (!request.IsCancellationRequested)
					await viewer.ShowDialog (this);
			} catch (OperationCanceledException) when (request.IsCancellationRequested) {
				return;
			} catch (Exception ex) when (RuleChoices.IsRuleError (ex)) {
				Status.Text = string.Format (Texts.PreviewError, ex.Message);
			} finally {
				operation = null;
				UpdateButtons ();
			}
		}

		void OnClosing (object? sender, WindowClosingEventArgs e)
		{
			if (operation != null) {
				e.Cancel = true;
				operation.Cancel ();
			}
		}

		void OnClose (object? sender, RoutedEventArgs e) => Close ();
	}
}
