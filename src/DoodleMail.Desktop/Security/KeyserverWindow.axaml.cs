// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Presents public key matches without changing the local key store.
	/// </summary>
	/// <remarks>
	/// The dialog returns <see langword="true"/> when the selected certificate is ready for the caller to import.
	/// Closing the window cancels any pending lookup or download.
	/// </remarks>
	internal partial class KeyserverWindow : Window
	{
		List<KeyserverMatch> matches = [];
		CancellationTokenSource? active;

		/// <summary>
		/// Opens an empty lookup form without contacting the keyserver.
		/// </summary>
		/// <remarks>
		/// The initial provider is keys.openpgp.org. The query is sent only when the user starts a search.
		/// </remarks>
		internal KeyserverWindow ()
		{
			InitializeComponent ();
			Provider.SelectedItem = Directory;
			Opened += (_, _) => Query.Focus ();
		}

		/// <summary>
		/// Gets the public certificate selected for import.
		/// </summary>
		/// <value>The binary public key ring, or <see langword="null"/> until the selection succeeds.</value>
		internal byte[]? Certificate { get; private set; }

		void OnQueryChanged (object? sender, TextChangedEventArgs e) => ResetResults ();

		void OnSourceChanged (object? sender, SelectionChangedEventArgs e)
		{
			QueryLabel.Content = Provider.SelectedItem == Domain ? Localization.Security.ExactEmailAddress :
				Provider.SelectedItem == Ubuntu ? Localization.Security.NameEmailAddressOrFingerprint : Localization.Security.ExactEmailAddressOrFullFingerprint;
			ResetResults ();
		}

		void ResetResults ()
		{
			matches = [];
			ShowUnnamed.IsVisible = false;
			Results.ItemsSource = null;
			Status.Text = "";
			Search.IsEnabled = !string.IsNullOrWhiteSpace (Query.Text);
		}

		void OnSelection (object? sender, SelectionChangedEventArgs e) => Import.IsEnabled = active == null && Results.SelectedItem != null;

		async void OnSearch (object? sender, RoutedEventArgs e) => await LookupAsync (null);

		void OnFilter (object? sender, RoutedEventArgs e) => DisplayMatches ();

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		void DisplayMatches ()
		{
			int unnamed = matches.Count (match => match.Identities.Length == 0);
			bool filter = unnamed > 0 && matches.Count > 1;

			ShowUnnamed.IsVisible = filter;
			ShowUnnamed.Content = string.Format (Localization.Security.ShowKeysWithoutAListedIdentityFormat, unnamed);

			var visible = filter && ShowUnnamed.IsChecked != true ? matches.Where (match => match.Identities.Length != 0).ToList () : matches;

			Results.ItemsSource = visible;

			if (Provider.SelectedItem == Domain)
				Status.Text = matches.Count == 0 ? Localization.Security.TheDomainReturnedNoKeyForThisAddress : string.Format (Localization.Security.PublishedByTheEmailDomainCompareTheFingerprint, matches.Count);
			else if (Provider.SelectedItem == Directory)
				Status.Text = matches.Count != 0 ? Localization.Security.FoundOnKeysOpenpgpOrgCompareTheFingerprint :
					KeyserverLookup.IsDomainQuery ((Query.Text ?? "").Trim ()) ? Localization.Security.NoMatchOnKeysOpenpgpOrgTryEmail : Localization.Security.NoMatchOnKeysOpenpgpOrgTryThe;
			else if (matches.Count == 0)
				Status.Text = Localization.Security.NoMatchOnTheUbuntuKeyserverTryKeys;
			else if (visible.Count < matches.Count)
				Status.Text = string.Format (Localization.Security.KeyserverResults, matches.Count, visible.Count) + " " +
					(KeyserverLookup.IsDomainQuery ((Query.Text ?? "").Trim ()) ? Localization.Security.TryEmailDomainWKDOrSearchForA : Localization.Security.TrySearchingForAKnownFullFingerprint);
			else
				Status.Text = Plural.Format (nameof (Localization.Counts.KeyserverOther), matches.Count);
		}

		async void OnImport (object? sender, RoutedEventArgs e)
		{
			if (Results.SelectedItem is KeyserverMatch selected)
				await LookupAsync (selected);
		}

		async Task LookupAsync (KeyserverMatch? selected)
		{
			if (active != null)
				return;

			using var request = new CancellationTokenSource ();

			active = request;
			Query.IsEnabled = Search.IsEnabled = Provider.IsEnabled = ShowUnnamed.IsEnabled = Results.IsEnabled = Import.IsEnabled = false;

			try {
				if (selected == null) {
					Results.ItemsSource = null;
					ShowUnnamed.IsVisible = false;
					ShowUnnamed.IsChecked = false;
					Status.Text = string.Format (Localization.Security.SearchingProvider, (Provider.SelectedItem as ComboBoxItem)?.Content);

					var query = (Query.Text ?? "").Trim ();

					matches = Provider.SelectedItem == Domain ? await KeyserverLookup.SearchDomainAsync (query, request.Token) :
						Provider.SelectedItem == Ubuntu ? await KeyserverLookup.SearchAsync (query, request.Token) : await KeyserverLookup.SearchDirectoryAsync (query, request.Token);

					request.Token.ThrowIfCancellationRequested ();

					DisplayMatches ();
				} else {
					Status.Text = Localization.Security.DownloadingTheSelectedPublicKey;

					var bytes = selected.Certificate ?? await KeyserverLookup.DownloadAsync (selected, request.Token);

					request.Token.ThrowIfCancellationRequested ();

					Certificate = bytes;
					Close (true);
				}
			} catch (OperationCanceledException) {
				if (!request.IsCancellationRequested)
					Status.Text = Localization.Security.TheLookupTimedOutTryAgain;
			} catch (Exception ex) when (ex is HttpRequestException || OpenPgpProfile.IsKeyError (ex)) {
				Status.Text = string.Format (Localization.Security.PublicKeyLookupFailed, ex.Message);
			} finally {
				active = null;
				Query.IsEnabled = Search.IsEnabled = Provider.IsEnabled = ShowUnnamed.IsEnabled = Results.IsEnabled = true;
				Import.IsEnabled = Results.SelectedItem != null;
			}
		}

		/// <summary>
		/// Cancels outstanding network work when the user leaves the dialog.
		/// </summary>
		/// <param name="e">The close notification passed to the base window after requesting cancellation.</param>
		protected override void OnClosed (EventArgs e)
		{
			active?.Cancel ();
			base.OnClosed (e);
		}
	}
}
