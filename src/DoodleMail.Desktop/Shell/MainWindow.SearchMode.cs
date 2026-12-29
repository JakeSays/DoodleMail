// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		readonly SearchModeSession searchMode;
		SearchSyntax searchSyntax => searchMode.Syntax;

		void InitializeSearchMode ()
		{
			SearchField.SizeChanged += (_, _) => UpdateSearchActivity ();
			SearchBox.GotFocus += (_, _) => SemanticFocus.IsVisible = searchMode.Semantic;
			SearchBox.LostFocus += (_, _) => SemanticFocus.IsVisible = false;

			ModePicker.IsVisible = SemanticModel.SearchEnabled;
			searchMode.Changed += ShowSearchMode;
			searchMode.RetryRequested += SubmitSearch;
			Messages.ChangeResultMode.Click += (_, _) => searchMode.Retry ();
			Messages.DismissRecovery.Click += (_, _) => {
				searchMode.Dismiss ();
				Messages.ModeRecovery.IsVisible = false;
			};

			UpdateSearchHint (Preferences.User.SearchSyntax);
		}

		void UpdateSearchHint (SearchSyntax syntax)
		{
			searchMode.Syntax = syntax;
			CloseSearchSuggestions ();
			SearchBox.PlaceholderText = ModePicker.IsVisible ? Localization.Shell.SearchMailOrJustDescribeWhatYoureLooking : Localization.Shell.SearchMail;
			searchMode.Evaluate (refresh: true);
			if (!ModePicker.IsVisible)
				Messages.ModeRecovery.IsVisible = false;
		}

		void ShowSearchMode ()
		{
			bool prose = searchMode.NaturalLanguage;

			SemanticFocus.IsVisible = searchMode.Semantic && SearchBox.IsFocused;
			SearchOptionsButton.IsEnabled = !prose;
			ToolTip.SetTip (SearchBox, prose ?
				Localization.Shell.TryUnreadEmailsFromJeffLastMonthAbout :
				string.Format (Localization.Shell.TypeAWordOrPhraseUseTabTo, searchSyntax));
			UpdateSearchActivity ();

			if (prose) {
				CloseSearchSuggestions ();
			} else if (SearchBox.IsFocused && !searchSuggestionsPending) {
				searchSuggestionsPending = true;
				Dispatcher.UIThread.Post (RefreshSearchSuggestions);
			}
		}

		void UpdateSearchActivity ()
		{
			bool loading = searchMode.Semantic && search is { Busy: true, Semantics: not null } state && state.Text == SearchBox.Text?.Trim ();

			ModePicker.ShowLoading (loading);
			EnterHint.IsVisible = ModePicker.IsVisible && SearchField.Bounds.Width >= 460 && !string.IsNullOrWhiteSpace (SearchBox.Text);
			EnterHint.Content = searchMode.Semantic ? Localization.Shell.Ask : Localization.Shell.Search;
		}

		void SetSearchText (string text, bool byMeaning)
		{
			searchMode.SetText (text, byMeaning);
		}

		void ClearSearchText ()
		{
			SearchBox.Clear ();
			searchMode.Evaluate ();
			searchMode.ShowResults ("", false);
			Messages.ModeRecovery.IsVisible = false;
		}

		void ShowModeRecovery (FolderSearch state)
		{
			bool semantic = state.Query.Description != null;

			searchMode.ShowResults (state.Text, semantic, state.SimilarTo != null);
			Messages.ModeRecovery.IsVisible = ModePicker.IsVisible && searchMode.CanRecover;
			if (!Messages.ModeRecovery.IsVisible)
				return;

			Messages.RecoveryText.Text = semantic ? string.Format (Localization.Shell.ShowingResultsRelatedTo, state.Text) : string.Format (Localization.Shell.KeywordResultsFor, state.Text);
			Messages.ChangeResultMode.Content = semantic ? Localization.Shell.SearchAsKeywordsInstead : Localization.Shell.TrySemanticSearch;
		}
	}
}
