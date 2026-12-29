// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		/// <summary>
		/// Displays a Scout provider with its bundled logo or a theme-colored symbol.
		/// </summary>
		internal sealed record ScoutProviderRow (string Name, string? LogoName = null, Geometry? Glyph = null)
		{
			/// <summary>
			/// Gets the shared logo when this provider is displayed, or null for a themed symbol.
			/// </summary>
			public IImage? Logo => LogoName != null ? ProviderLogos.Get (LogoName) : null;

			/// <summary>
			/// Returns the provider label for keyboard search and accessibility.
			/// </summary>
			public override string ToString () => Name;
		}

		internal readonly ScoutProviderRow ScoutCopilot = new ScoutProviderRow ("GitHub Copilot", "githubcopilot");
		internal readonly ScoutProviderRow ScoutChatGPT = new ScoutProviderRow ("ChatGPT", "openai");
		internal readonly ScoutProviderRow ScoutClaude = new ScoutProviderRow ("Claude", "claude");
		internal readonly ScoutProviderRow ScoutOllama = new ScoutProviderRow ("Ollama", "ollama");
		internal readonly ScoutProviderRow ScoutLMStudio = new ScoutProviderRow ("LM Studio", "lmstudio");
		internal readonly ScoutProviderRow ScoutCustom = new ScoutProviderRow (Localization.Settings.ScoutCustom, Glyph: (Geometry?) App.Current.Resource ("PlugConnected"));
		internal readonly ScoutProviderRow ScoutOff = new ScoutProviderRow (Localization.Settings.None, Glyph: Geometry.Parse (
			"M8,0 A8,8 0 1 1 8,16 A8,8 0 1 1 8,0 Z M4,3 A6.4,6.4 0 0 1 13,12 Z M12,13 A6.4,6.4 0 0 1 3,4 Z"));

		const string OllamaEndpoint = "http://127.0.0.1:11434/v1";
		const string LMStudioEndpoint = "http://127.0.0.1:1234/v1";
		ScoutConnection? savedScout;
		CancellationTokenSource? scoutRequest;
		string? copilotAccount;
		bool showingScout;

#if SCOUT_COPILOT_PROVIDER
		/// <summary>
		/// Checks the signed-in identity only on an explicit connect or refresh request.
		/// </summary>
		internal Func<CancellationToken, Task<ScoutCopilotProfile>> ConnectCopilotAsync { get; set; } = ScoutCopilotClient.ConnectAsync;
#endif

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

#if SCOUT_COPILOT_PROVIDER
			ScoutProvider.Items.Add (ScoutCopilot);
#else
			if (savedScout?.CopilotAccount != null)
				savedScout = null;
#endif
			ScoutProvider.Items.Add (ScoutChatGPT);
			InitializeChatGPT ();
			ScoutProvider.Items.Add (ScoutClaude);
			InitializeClaude ();
			ScoutProvider.Items.Add (ScoutOllama);
			ScoutProvider.Items.Add (ScoutLMStudio);
			ScoutProvider.Items.Add (ScoutCustom);
			ScoutProvider.Items.Add (ScoutOff);
			ShowScout (savedScout);
			ScoutProvider.SelectionChanged += (_, _) => {
				if (showingScout)
					return;

				var provider = ScoutProvider.SelectedItem as ScoutProviderRow;
				var endpoint = provider == ScoutOllama ? OllamaEndpoint : provider == ScoutLMStudio ? LMStudioEndpoint : string.Empty;

				if (provider == ScoutClaude && savedScout?.ClaudeKeyId != null) {
					ShowScout (savedScout);
				} else {
					ShowScout (provider == ScoutOff ? null : new ScoutConnection (endpoint, string.Empty) {
						CopilotAccount = provider == ScoutCopilot ? string.Empty : null,
						ChatGPTAccount = provider == ScoutChatGPT ? Guid.Empty : null,
						ClaudeKeyId = provider == ScoutClaude ? Guid.Empty : null
					});
				}

				EditScout ();

				if (provider == ScoutChatGPT && ChatGPTPicker.SelectedItem == null)
					ScoutStatus.Text = Localization.Settings.ScoutChatGPTStorage;
			};
			ScoutDisconnect.Click += (_, _) => ScoutProvider.SelectedItem = ScoutOff;
			ScoutCopilotModel.SelectionChanged += (_, _) => {
				if (!showingScout)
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
				bool copilot = connection?.CopilotAccount != null;
				bool chatGPT = connection?.ChatGPTAccount != null;
				bool claude = connection?.ClaudeKeyId != null;

				ScoutProvider.SelectedItem = connection switch {
					null => ScoutOff,
					{ CopilotAccount: not null } => ScoutCopilot,
					{ ChatGPTAccount: not null } => ScoutChatGPT,
					{ ClaudeKeyId: not null } => ScoutClaude,
					{ Endpoint: OllamaEndpoint } => ScoutOllama,
					{ Endpoint: LMStudioEndpoint } => ScoutLMStudio,
					_ => ScoutCustom
				};
				ScoutOptions.IsVisible = connection != null;
				ScoutLocalOptions.IsVisible = connection?.IsCloud != true;
				ScoutCopilotOptions.IsVisible = copilot;
				ScoutChatGPTOptions.IsVisible = chatGPT;
				ScoutClaudeOptions.IsVisible = claude;
				ShowCopilot (connection?.CopilotAccount, connection is { CopilotAccount: not null, IsConfigured: true } ? [connection.Model] : [], connection?.Model);
				ScoutEndpoint.IsReadOnly = !ReferenceEquals (ScoutProvider.SelectedItem, ScoutCustom);
				ScoutEndpoint.Text = ScoutLocalOptions.IsVisible ? connection?.Endpoint : null;
				ScoutModel.ItemsSource = null;
				ScoutModel.Text = ScoutLocalOptions.IsVisible ? connection?.Model : null;
				ScoutStatus.Text = null;
				ShowClaude (claude ? connection : null);

				if (connection?.ChatGPTAccount is { } id)
					ShowChatGPT (id, connection.Model);
			} finally {
				showingScout = false;
			}
		}

		void ShowCopilot (string? account, string[] models, string? model)
		{
			copilotAccount = account;
			ScoutAccount.Text = string.IsNullOrEmpty (account) ? Localization.Settings.ScoutCopilotConnect :
				string.Format (Localization.Settings.ScoutCopilotAccount, account);
			ScoutDisconnect.IsVisible = !string.IsNullOrEmpty (account);
			ScoutConnect.Content = ScoutDisconnect.IsVisible ? Localization.Settings.ScoutListModels : Localization.Settings.ScoutConnect;
			ScoutCopilotModel.ItemsSource = models;
			ScoutCopilotModel.IsEnabled = models.Length > 0;
			ScoutCopilotModel.SelectedItem = model != null && models.Contains (model) ? model : null;
		}

		ScoutConnection? ScoutSelection {
			get {
				if (ReferenceEquals (ScoutProvider.SelectedItem, ScoutOff))
					return null;

				if (ReferenceEquals (ScoutProvider.SelectedItem, ScoutClaude)) {
					var model = ClaudeModels.SelectedItem as string ?? string.Empty;

					return new ScoutConnection (string.Empty, model) {
						ClaudeKeyId = claudeKeyId, SupportsLowEffort = claudeLowEffortModels?.Contains (model) == true
					};
				}

				if (ReferenceEquals (ScoutProvider.SelectedItem, ScoutChatGPT)) {
					var model = ChatGPTModels.SelectedItem as ChatGPTModel;

					return new ScoutConnection (string.Empty, model?.Slug ?? string.Empty) {
						ChatGPTAccount = (ChatGPTPicker.SelectedItem as ChatGPTAccount)?.Id ?? Guid.Empty,
						SupportsLowEffort = model?.SupportsLowEffort == true
					};
				}

				if (ReferenceEquals (ScoutProvider.SelectedItem, ScoutCopilot))
					return new ScoutConnection (string.Empty, ScoutCopilotModel.SelectedItem as string ?? string.Empty) { CopilotAccount = copilotAccount ?? string.Empty };

				return new ScoutConnection (ScoutEndpoint.Text?.Trim () ?? "", ScoutModel.Text?.Trim () ?? "");
			}
		}

		void EditScout (bool cancelRequest = true)
		{
			if (cancelRequest)
				scoutRequest?.Cancel ();

			ScoutStatus.Text = null;
			Edit (savedScout, ScoutSelection, (p, value) => p.Scout = value, ShowScout, ApplyScout);
		}

		bool ValidateScout (ScoutConnection? selection, bool requireModel)
		{
			if (selection == null)
				return true;

			if (selection.ClaudeKeyId != null)
				return ValidateClaude (selection, requireModel);

			if (selection.ChatGPTAccount != null) {
				if (ChatGPTPicker.SelectedItem == null) {
					ScoutStatus.Text = Localization.Settings.ScoutChatGPTStorage;
					return false;
				}

				if (!requireModel || (selection.IsConfigured && ChatGPTPicker.SelectedItem is ChatGPTAccount { CanUsePlan: true }))
					return true;

				ScoutStatus.Text = ChatGPTPrompt ();
				(ChatGPTModels.IsEnabled ? (Control) ChatGPTModels : ChatGPTContinue).Focus ();
				return false;
			}

			if (selection.CopilotAccount != null) {
				if (!requireModel || selection.IsConfigured)
					return true;

				ScoutStatus.Text = string.IsNullOrEmpty (selection.CopilotAccount) ?
					Localization.Settings.ScoutCopilotConnect : Localization.Settings.ScoutCopilotChoose;
				(ScoutCopilotModel.IsEnabled ? (Control) ScoutCopilotModel : ScoutConnect).Focus ();
				return false;
			}

			if (ScoutConnection.LocalAddress (selection.Endpoint) == null) {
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

			using var stop = new CancellationTokenSource ();

			scoutRequest = stop;
			ClaudeList.IsEnabled = ClaudeModels.IsEnabled = false;
			ChatGPTPicker.IsEnabled = ChatGPTContinue.IsEnabled = ChatGPTList.IsEnabled = ChatGPTSignOut.IsEnabled = ChatGPTModels.IsEnabled = false;
			ScoutConnect.IsEnabled = ScoutListModels.IsEnabled = ScoutTest.IsEnabled = false;
			ScoutCancel.IsVisible = true;
			ScoutStatus.Text = test ? Localization.Settings.ScoutTesting : Localization.Settings.ScoutListing;

			try {
				if (selection.ClaudeKeyId is { } id) {
					await RequestClaudeAsync (test, id, selection.Model, stop.Token);
					return;
				}

				if (selection.ChatGPTAccount != null) {
					await RequestChatGPTAsync (sender, selection, stop.Token);
					return;
				}

#if SCOUT_COPILOT_PROVIDER
				if (!test && selection.CopilotAccount != null) {
					var profile = await ConnectCopilotAsync (stop.Token);

					stop.Token.ThrowIfCancellationRequested ();
					showingScout = true;
					try {
						ShowCopilot (profile.Account, profile.Models, profile.Account == selection.CopilotAccount ? selection.Model : null);
					} finally {
						showingScout = false;
					}

					EditScout (cancelRequest: false);
					ScoutStatus.Text = Localization.Settings.ScoutCopilotChoose;
					if (ScoutCopilotModel.IsEffectivelyVisible)
						ScoutCopilotModel.IsDropDownOpen = true;
					return;
				}
#endif
				if (test) {
					const string prompt = "Reply with just the word OK.";

#if SCOUT_COPILOT_PROVIDER
					if (selection.CopilotAccount != null)
						await ScoutCopilotClient.CompleteAsync (selection, [], prompt, null, null, stop.Token);
					else
#endif
						await new OpenAIChatClient (selection.Endpoint).CompleteAsync (selection.Model, prompt, stop.Token);

					stop.Token.ThrowIfCancellationRequested ();

					ScoutStatus.Text = Localization.Settings.ScoutTestSucceeded;
				} else {
					var models = await new OpenAIChatClient (selection.Endpoint).ListModelsAsync (stop.Token);

					stop.Token.ThrowIfCancellationRequested ();

					ScoutModel.ItemsSource = models;
					ScoutStatus.Text = models.Length == 0 ? Localization.Settings.ScoutNoModels : Localization.Settings.ScoutChooseModel;

					if (models.Length > 0 && ScoutModel.IsEffectivelyVisible) {
						ScoutModel.Focus ();
						ScoutModel.IsDropDownOpen = true;
					}
				}
#if SCOUT_COPILOT_PROVIDER
			} catch (ScoutCopilotException ex) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = ex.Message;
#endif
			} catch (Exception ex) when (selection.ClaudeKeyId != null && ClaudeException.Describe (ex) is { } message) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = message;
			} catch (Exception ex) when (selection.ChatGPTAccount != null && ChatGPTException.IsExpected (ex)) {
				if (!stop.IsCancellationRequested)
					ScoutStatus.Text = ChatGPTException.Describe (ex);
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
				ClaudeList.IsEnabled = true;
				ClaudeModels.IsEnabled = ClaudeModels.ItemCount > 0;
				ChatGPTPicker.IsEnabled = ChatGPTContinue.IsEnabled = ChatGPTList.IsEnabled = ChatGPTSignOut.IsEnabled = true;
				ChatGPTModels.IsEnabled = ChatGPTModels.ItemCount > 0;
				ScoutCancel.IsVisible = false;
				ScoutConnect.IsEnabled = ScoutListModels.IsEnabled = ScoutTest.IsEnabled = true;
			}
		}
	}
}
