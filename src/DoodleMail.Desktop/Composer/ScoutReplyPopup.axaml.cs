// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers a reply prompt without taking focus from the body until explicitly opened.
	/// Only Insert returns a completed suggestion.
	/// </summary>
	internal partial class ScoutReplyPopup : Popup
	{
		CancellationTokenSource? request;
		HtmlEditor? htmlEditor;
		ScoutPanel? scout;
		ScoutConnection? selection;
		ReadOnlyMemory<char> body;
		ScoutMail? original;
		string? suggestion;

		/// <summary>
		/// Initializes the collapsed hint and cancels pending generation on dismissal.
		/// </summary>
		public ScoutReplyPopup ()
		{
			InitializeComponent ();
			Closed += (_, _) => ResetPrompt ();
			Bubble.KeyDown += (_, e) => HandleKey (e, false);
			PropertyChanged += (_, e) => {
				if (e.Property == IsEffectivelyEnabledProperty && !IsEffectivelyEnabled)
					IsOpen = false;
			};
		}

		/// <summary>
		/// Raised when the user chooses Insert or cancels back to the editor without a suggestion.
		/// </summary>
		internal event Action<string?>? Finished;

		bool Available => selection != null && !body.IsEmpty && IsEffectivelyEnabled;

		/// <summary>
		/// Watches the two editors for the lifetime of a fresh reply. The signature and quote
		/// are already in place; only subsequent changes should dismiss the bubble.
		/// </summary>
		internal void WatchEditors (TextBox plain, HtmlEditor html)
		{
			htmlEditor = html;
			html.ContentChanged += (_, _) => IsOpen = false;
			plain.PropertyChanged += (_, e) => {
				if (e.Property == TextBox.TextProperty)
					IsOpen = false;
			};
		}

		/// <summary>
		/// Offers Scout on a fresh reply without moving the caret or processing the original message.
		/// </summary>
		internal void ShowHint ()
		{
			if (Available)
				IsOpen = true;
		}

		/// <summary>
		/// Dismisses the bubble before Escape can close the composer. Only a modified slash
		/// in a reply editor opens the prompt; ordinary text input stays with the editor.
		/// </summary>
		internal bool HandleKey (KeyEventArgs e, bool inBody)
		{
			if (IsOpen && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None) {
				e.Handled = true;
				OnCancel (this, e);
				return true;
			}

			if (!inBody || !Available ||
				(e.KeyModifiers != KeyModifiers.Control && !(OperatingSystem.IsMacOS () && e.KeyModifiers == KeyModifiers.Meta)) ||
				(e.Key is not (Key.OemQuestion or Key.Divide) && e.KeySymbol != "/"))
				return false;

			e.Handled = true;
			ShowPrompt ();
			return true;
		}

		/// <summary>
		/// Discards the previous provider's prompt and captures only the original reader markup.
		/// </summary>
		internal void Configure (ScoutPanel scout, ScoutConnection? selection, ReadOnlyMemory<char> body)
		{
			IsOpen = false;
			this.scout = scout;
			this.selection = selection;
			this.body = body;
			htmlEditor?.SetReplyShortcut (selection != null && !body.IsEmpty);
		}

		/// <summary>
		/// Shows the destination and instructions without contacting the provider or reading the draft.
		/// </summary>
		internal void ShowPrompt ()
		{
			if (!Available || selection == null)
				return;

			if (!Prompt.IsVisible) {
				original = ScoutMail.FromBody (body);
				Notice.Text = string.Format (Localization.Composer.ReplyNotice, ScoutMail.MaxText, selection.ProviderName);
				Partial.IsVisible = original?.Partial == true;
				Instructions.IsEnabled = Generate.IsEnabled = original != null;
				Status.Text = original == null ? Localization.Shell.ScoutNoText : null;
				Prompt.IsVisible = true;
			}

			IsOpen = true;

			if (!Instructions.Focus ())
				Cancel.Focus ();
		}

		void ResetPrompt ()
		{
			var pending = request;

			request = null;
			pending?.Cancel ();
			Tone.Flyout?.Hide ();
			original = null;
			suggestion = null;
			Instructions.IsUndoEnabled = false;
			Instructions.Clear ();
			Instructions.IsUndoEnabled = true;
			Instructions.IsReadOnly = false;
			Preview.Text = null;
			Actions.IsEnabled = true;
			Generate.Content = Localization.Composer.GenerateReply;
			Insert.IsEnabled = Shorten.IsVisible = Tone.IsVisible = false;
			Result.IsVisible = Prompt.IsVisible = false;
		}

		void OnHint (object? sender, RoutedEventArgs e)
		{
			ShowPrompt ();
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
			if (!IsOpen || scout == null || selection == null || original == null || request != null || (revise && suggestion == null))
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
			Result.IsVisible = true;
			Preview.Text = null;
			Scroller.ScrollToHome ();

			var (reply, error) = await scout.DraftReplyAsync (selection, context, prompt, progress, stop.Token);

			if (request != stop)
				return;

			request = null;
			timing.Mark (reply == null ? "failed" : "completed");
			suggestion = reply ?? suggestion;
			Result.IsVisible = suggestion != null;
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
			if (IsOpen && request == null && suggestion is { } reply) {
				IsOpen = false;
				Finished?.Invoke (reply);
			}
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			IsOpen = false;
			Finished?.Invoke (null);
		}
	}
}
