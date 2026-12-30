// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Previews a reply separately from the draft. Only Insert returns a completed suggestion.
	/// </summary>
	internal partial class ScoutReplyWindow : Window
	{
		readonly ScoutPanel scout;
		readonly ScoutConnection selection;
		readonly ScoutMail? original;
		CancellationTokenSource? request;
		string? suggestion;

		/// <summary>
		/// Shows the destination and scope without contacting the provider or reading the draft.
		/// </summary>
		internal ScoutReplyWindow (ScoutPanel scout, ScoutConnection selection, ScoutMail? original)
		{
			this.scout = scout;
			this.selection = selection;
			this.original = original;
			InitializeComponent ();

			Notice.Text = string.Format (Localization.Composer.ReplyNotice, ScoutMail.MaxText, selection.ProviderName);
			Partial.IsVisible = original?.Partial == true;
			Instructions.IsEnabled = Generate.IsEnabled = original != null;
			Status.Text = original == null ? Localization.Shell.ScoutNoText : Localization.Composer.ReplyReview;
			Opened += (_, _) => Instructions.Focus ();
			Closed += (_, _) => {
				var pending = request;

				request = null;
				pending?.Cancel ();
			};
		}

		async void OnGenerate (object? sender, RoutedEventArgs e)
		{
			await GenerateAsync (Localization.Composer.GenerateReplyPrompt, false);
		}

		async void OnShorten (object? sender, RoutedEventArgs e)
		{
			await GenerateAsync (Localization.Composer.ShortenReplyPrompt, true);
		}

		async void OnTone (object? sender, RoutedEventArgs e)
		{
			if (sender is MenuItem item)
				await GenerateAsync (string.Format (Localization.Composer.ReplyTonePrompt, item.Header), true);
		}

		async Task GenerateAsync (string prompt, bool revise)
		{
			if (!IsVisible || original == null || request != null || (revise && suggestion == null))
				return;

			using var timing = ActionTiming.Start ("Scout.DraftReply");
			using var stop = new CancellationTokenSource ();
			var context = revise ? original with { PreviousSuggestion = suggestion } : original;
			var progress = new ScoutSummaryProgress (timing, selection.SupportsLowEffort, text => {
				if (request == stop)
					Preview.Text = text;
			});

			if (!string.IsNullOrWhiteSpace (Instructions.Text))
				prompt += "\n" + Instructions.Text.Trim ();

			request = stop;
			Actions.IsEnabled = Insert.IsEnabled = false;
			Instructions.IsReadOnly = true;
			Status.Text = Localization.Composer.DraftingReply;
			Preview.Text = null;
			Scroller.ScrollToHome ();

			var (reply, error) = await scout.DraftReplyAsync (selection, context, prompt, progress, stop.Token);

			if (request != stop)
				return;

			request = null;
			timing.Mark (reply == null ? "failed" : "completed");
			suggestion = reply ?? suggestion;
			Preview.Text = suggestion;
			Status.Text = error ?? Localization.Composer.ReplyReview;
			Instructions.IsReadOnly = false;
			Actions.IsEnabled = true;
			Insert.IsEnabled = Shorten.IsVisible = Tone.IsVisible = suggestion != null;
			if (suggestion != null)
				Generate.Content = Localization.Composer.RegenerateReply;
		}

		void OnInsert (object? sender, RoutedEventArgs e)
		{
			if (request == null && suggestion != null)
				Close (suggestion);
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close ();
		}
	}
}
