// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		const string OllamaEndpoint = "http://127.0.0.1:11434/v1";
		const string LMStudioEndpoint = "http://127.0.0.1:1234/v1";
		ScoutConnection? savedScout;
		CancellationTokenSource? scoutRequest;
		bool showingScout;

		/// <summary>
		/// Opens the Scout provider page without querying the selected service.
		/// </summary>
		internal void ShowScoutSettings ()
		{
			AiTab.IsSelected = true;
			ScoutNav.IsChecked = true;
		}

		void InitializeScout ()
		{
			savedScout = Preferences.User.Scout;
			ShowScout (savedScout);
			ScoutProvider.SelectionChanged += (_, _) => {
				if (showingScout)
					return;

				var provider = ScoutProvider.SelectedItem;
				var endpoint = provider == ScoutOllama ? OllamaEndpoint : provider == ScoutLMStudio ? LMStudioEndpoint : "";

				ShowScout (provider == ScoutOff ? null : new ScoutConnection (endpoint, ""));
				EditScout ();
			};
			ScoutEndpoint.PropertyChanged += (_, e) => {
				if (e.Property == TextBox.TextProperty && !showingScout) {
					ScoutModel.ItemsSource = null;
					EditScout ();
				}
			};
			ScoutModel.PropertyChanged += (_, e) => {
				if (e.Property == AutoCompleteBox.TextProperty && !showingScout)
					EditScout ();
			};
		}

		void ShowScout (ScoutConnection? connection)
		{
			scoutRequest?.Cancel ();
			showingScout = true;

			try {
				ScoutProvider.SelectedItem = connection == null ? ScoutOff : connection.Endpoint switch {
					OllamaEndpoint => ScoutOllama,
					LMStudioEndpoint => ScoutLMStudio,
					_ => ScoutCustom
				};
				ScoutOptions.IsVisible = connection != null;
				ScoutEndpoint.IsReadOnly = ScoutProvider.SelectedItem != ScoutCustom;
				ScoutEndpoint.Text = connection?.Endpoint;
				ScoutModel.ItemsSource = null;
				ScoutModel.Text = connection?.Model;
				ScoutStatus.Text = null;
			} finally {
				showingScout = false;
			}
		}

		ScoutConnection? ScoutSelection => ScoutProvider.SelectedItem == ScoutOff ? null :
			new ScoutConnection (ScoutEndpoint.Text?.Trim () ?? "", ScoutModel.Text?.Trim () ?? "");

		void EditScout ()
		{
			scoutRequest?.Cancel ();
			ScoutStatus.Text = null;
			Edit (savedScout, ScoutSelection, (p, value) => p.Scout = value, ShowScout, value => savedScout = value);
		}

		bool ValidateScout (ScoutConnection? selection, bool requireModel)
		{
			if (selection == null)
				return true;

			if (OpenAIChatClient.LocalAddress (selection.Endpoint) == null) {
				ScoutStatus.Text = Localization.Settings.ScoutInvalidEndpoint;
				ScoutEndpoint.Focus ();
				return false;
			}

			if (requireModel && selection.Model.Length == 0) {
				ScoutStatus.Text = Localization.Settings.ScoutEnterModel;
				ScoutModel.Focus ();
				return false;
			}

			return true;
		}

		void OnCancelScoutRequest (object? sender, RoutedEventArgs e)
		{
			scoutRequest?.Cancel ();
			ScoutStatus.Text = null;
		}

		async void OnScoutRequest (object? sender, RoutedEventArgs e)
		{
			bool test = sender == ScoutTest;

			if (scoutRequest != null || ScoutSelection is not { } selection || !ValidateScout (selection, test))
				return;

			var client = new OpenAIChatClient (selection.Endpoint);
			using var stop = new CancellationTokenSource ();

			scoutRequest = stop;
			ScoutListModels.IsEnabled = ScoutTest.IsEnabled = false;
			ScoutCancel.IsVisible = true;
			ScoutStatus.Text = test ? Localization.Settings.ScoutTesting : Localization.Settings.ScoutListing;

			try {
				if (test) {
					await client.CompleteAsync (selection.Model, "Reply with just the word OK.", stop.Token);

					stop.Token.ThrowIfCancellationRequested ();

					ScoutStatus.Text = Localization.Settings.ScoutTestSucceeded;
				} else {
					var models = await client.ListModelsAsync (stop.Token);

					stop.Token.ThrowIfCancellationRequested ();

					ScoutModel.ItemsSource = models;
					ScoutStatus.Text = models.Length == 0 ? Localization.Settings.ScoutNoModels : Localization.Settings.ScoutChooseModel;

					if (models.Length > 0 && ScoutModel.IsEffectivelyVisible) {
						ScoutModel.Focus ();
						ScoutModel.IsDropDownOpen = true;
					}
				}
			} catch (OperationCanceledException) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = Localization.Settings.ScoutTimeout;
			} catch (HttpRequestException ex) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = OpenAIChatClient.RequestError (ex);
			} catch (JsonException) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = Localization.Settings.ScoutInvalidResponse;
			} finally {
				scoutRequest = null;
				ScoutCancel.IsVisible = false;
				ScoutListModels.IsEnabled = ScoutTest.IsEnabled = true;
			}
		}
	}
}
