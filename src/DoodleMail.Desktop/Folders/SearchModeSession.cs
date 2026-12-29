// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the editor's pending mode separate from the query currently displayed in the list.
	/// </summary>
	internal sealed class SearchModeSession
	{
		readonly DispatcherTimer delay = new DispatcherTimer ();
		readonly TextBox editor;
		readonly SearchModeButton picker;
		readonly SearchInputMode mode;
		string submitted = "";
		bool submittedSemantic;
		bool pasting;

		/// <summary>
		/// Connects a search field and its menu for the lifetime of the owning window.
		/// </summary>
		internal SearchModeSession (TextBox editor, SearchModeButton picker, SearchDetectionOptions? options)
		{
			this.editor = editor;
			this.picker = picker;
			mode = new SearchInputMode (options);
			delay.Interval = mode.Delay;
			delay.Tick += (_, _) => Evaluate ();
			editor.DetachedFromVisualTree += (_, _) => delay.Stop ();
			editor.PastingFromClipboard += (_, _) => pasting = true;
			editor.PropertyChanged += (_, e) => {
				if (e.Property == TextBox.TextProperty)
					Schedule ();
			};
			picker.ModeSelected += Select;
			picker.Flyout!.Closed += (_, _) => Dispatcher.UIThread.Post (RestoreFocus);
		}

		/// <summary>
		/// Gets or sets the operator dialect used to classify this input.
		/// </summary>
		internal SearchSyntax Syntax { get; set; }

		/// <summary>
		/// Gets whether the current input will run against locally cached mail by meaning.
		/// </summary>
		internal bool Semantic => mode.Semantic;

		/// <summary>
		/// Gets whether the editor expects prose rather than operators and saved expressions.
		/// </summary>
		internal bool NaturalLanguage => mode.Semantic && !mode.ExplicitTopic;

		/// <summary>
		/// Gets whether the displayed query offers an alternate mode, independently of pending edits.
		/// </summary>
		internal bool CanRecover { get; private set; }

		/// <summary>
		/// Signals a change to the input mode or its manual override.
		/// </summary>
		internal event Action? Changed;

		/// <summary>
		/// Requests resubmission of the displayed query after an explicit mode change.
		/// </summary>
		internal event Action? RetryRequested;

		void RestoreFocus ()
		{
			var start = editor.SelectionStart;
			var end = editor.SelectionEnd;

			editor.Focus ();
			editor.SelectionStart = start;
			editor.SelectionEnd = end;
		}

		/// <summary>
		/// Processes the mode shortcut and flushes pending detection before handling
		/// completions or submitting the query. Returns true if the shortcut consumed the key.
		/// </summary>
		internal bool HandleKey (KeyEventArgs e)
		{
			pasting = false;

			if (picker.IsVisible && e.Key == Key.S && e.KeyModifiers == (KeyModifiers.Shift |
				(OperatingSystem.IsMacOS () ? KeyModifiers.Meta : KeyModifiers.Control))) {
				Select (mode.Next);
				e.Handled = true;
				return true;
			}

			if (e.Key == Key.Enter)
				Evaluate ();

			return false;
		}

		void Schedule ()
		{
			delay.Stop ();

			if (pasting || string.IsNullOrWhiteSpace (editor.Text)) {
				pasting = false;
				Evaluate ();
			} else if (picker.IsVisible) {
				delay.Start ();
			}
		}

		void Display ()
		{
			picker.IsEnabled = !mode.ExplicitTopic;
			picker.ShowMode (mode);
			Changed?.Invoke ();
		}

		/// <summary>
		/// Flushes pending detection before submission or when search availability or syntax changes.
		/// </summary>
		internal void Evaluate (bool refresh = false)
		{
			var previous = mode.Semantic;
			var explicitTopic = mode.ExplicitTopic;
			var preference = mode.Override;

			delay.Stop ();
			mode.ByMeaning (editor.Text, Syntax, picker.IsVisible);

			if (refresh || mode.Semantic != previous || mode.ExplicitTopic != explicitTopic || mode.Override != preference)
				Display ();
		}

		/// <summary>
		/// Restores a query from an existing search, preserving its submitted interpretation.
		/// </summary>
		internal void SetText (string text, bool semantic)
		{
			editor.Text = text;
			delay.Stop ();

			if (mode.ByMeaning (text, Syntax, picker.IsVisible) != semantic && !mode.ExplicitTopic && picker.IsVisible && !string.IsNullOrWhiteSpace (text))
				mode.Override = semantic;

			Display ();
		}

		void Select (bool? preference)
		{
			delay.Stop ();
			mode.ByMeaning (editor.Text, Syntax, picker.IsVisible);

			if (!mode.ExplicitTopic)
				mode.Override = preference;

			Display ();

			// Never submit an unfinished edit while results for an earlier query are visible.
			if (submitted.Length > 0 && submitted == editor.Text?.Trim () && Semantic != submittedSemantic)
				RetryRequested?.Invoke ();
		}

		/// <summary>
		/// Captures the mode and ambiguity of the submitted text. Refreshes keep a dismissal;
		/// message-to-message comparisons have no user query to retry as keywords.
		/// </summary>
		internal void ShowResults (string text, bool semantic, bool similar = false)
		{
			if (submitted != text || submittedSemantic != semantic) {
				CanRecover = text.Length > 0 && !similar && picker.IsVisible && !MailSearchPlan.HasSemanticOperator (text, Syntax) &&
					(semantic || text == editor.Text?.Trim () && mode.Ambiguous);
			}

			submitted = text;
			submittedSemantic = semantic;
		}

		/// <summary>
		/// Hides the suggestion for this submitted query, including subsequent refreshes.
		/// </summary>
		internal void Dismiss () => CanRecover = false;

		/// <summary>
		/// Restores the displayed query and explicitly selects the other search mode.
		/// </summary>
		internal void Retry ()
		{
			if (!CanRecover || !picker.IsVisible)
				return;

			editor.Text = submitted;
			Select (!submittedSemantic);
			editor.Focus ();
		}
	}
}
