// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		/// <summary>
		/// Gets or sets the local registrations used for explicit ChatGPT requests.
		/// </summary>
		internal ChatGPTAccounts ChatGPTSessions { get; set; } = ChatGPTAccounts.Shared;

		/// <summary>
		/// Stops the active chat before revocation, even if the user later discards preference edits.
		/// </summary>
		internal Action<Guid>? SigningOutChatGPT { get; set; }

		void InitializeChatGPT ()
		{
			ChatGPTPicker.SelectionChanged += (_, _) => {
				if (showingScout)
					return;

				showingScout = true;

				try {
					SetChatGPTModels ([], null);
				} finally {
					showingScout = false;
				}

				EditScout ();
				ScoutStatus.Text = ChatGPTPrompt ();
			};
			ChatGPTModels.SelectionChanged += (_, _) => {
				if (!showingScout)
					EditScout ();
			};
		}

		string ChatGPTPrompt () => ChatGPTPicker.SelectedItem switch {
			ChatGPTAccount { CanUsePlan: true } => Localization.Settings.ScoutChatGPTChoose,
			ChatGPTAccount { SignedIn: true } => Localization.Settings.ScoutChatGPTConsent,
			_ => Localization.Settings.ScoutChatGPTSignIn
		};

		void SetChatGPTModels (ChatGPTModel[] models, string? slug)
		{
			var account = ChatGPTPicker.SelectedItem as ChatGPTAccount;

			ChatGPTSignOut.IsVisible = account?.SignedIn == true;
			ChatGPTList.IsVisible = ChatGPTPlan.IsVisible = account?.CanUsePlan == true;
			ChatGPTModels.ItemsSource = models;
			ChatGPTModels.IsEnabled = models.Length > 0;
			ChatGPTModels.SelectedItem = models.FirstOrDefault (item => item.Slug == slug);
		}

		void ShowChatGPT (Guid id, string model)
		{
			ChatGPTAccount[] accounts;

			try {
				accounts = ChatGPTSessions.List ();
			} catch (Exception ex) when (ChatGPTException.IsExpected (ex)) {
				ChatGPTPicker.ItemsSource = null;
				SetChatGPTModels ([], null);
				ScoutStatus.Text = Localization.Settings.ScoutChatGPTStorage;
				return;
			}

			var add = new ChatGPTAccount (Guid.Empty, Localization.Settings.AddAccount, false, false);
			var selected = id == Guid.Empty ? accounts.FirstOrDefault () ?? add :
				accounts.FirstOrDefault (account => account.Id == id) ?? add;
			var lowEffort = savedScout?.ChatGPTAccount == selected.Id && savedScout.Model == model && savedScout.SupportsLowEffort;

			ChatGPTPicker.ItemsSource = accounts.Append (add).ToArray ();
			ChatGPTPicker.SelectedItem = selected;
			SetChatGPTModels (selected.CanUsePlan && model.Length > 0 ? [new ChatGPTModel (model, model) { SupportsLowEffort = lowEffort }] : [], model);

			if (id != Guid.Empty && !selected.CanUsePlan)
				ScoutStatus.Text = ChatGPTPrompt ();
		}

		void RefreshChatGPT (Guid id, string model)
		{
			showingScout = true;

			try {
				ShowChatGPT (id, model);
			} finally {
				showingScout = false;
			}

			EditScout (cancelRequest: false);
		}

		async Task RequestChatGPTAsync (object? sender, ScoutConnection selection, CancellationToken cancellationToken)
		{
			var client = new ChatGPTClient (ChatGPTSessions);
			var id = selection.ChatGPTAccount!.Value;

			if (sender == ScoutTest) {
				await client.CompleteAsync (selection, [], "Reply with just the word OK.", null, null, cancellationToken);
				cancellationToken.ThrowIfCancellationRequested ();
				ScoutStatus.Text = Localization.Settings.ScoutTestSucceeded;
				return;
			}

			if (sender == ChatGPTSignOut) {
				SigningOutChatGPT?.Invoke (id);
				ScoutStatus.Text = Localization.Settings.ScoutChatGPTSigningOut;
				ScoutCancel.IsVisible = false;
				var confirmed = await ChatGPTSessions.SignOutAsync (id, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();
				RefreshChatGPT (id, string.Empty);
				ScoutStatus.Text = confirmed ? Localization.Settings.ScoutChatGPTSignedOut : Localization.Settings.ScoutChatGPTRevocation;
				return;
			}

			if (sender == ChatGPTContinue) {
				ScoutStatus.Text = Localization.Settings.ScoutChatGPTWaiting;
				id = await ChatGPTSessions.SignInAsync (id, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				RefreshChatGPT (id, selection.Model);

				if (ChatGPTPicker.SelectedItem is not ChatGPTAccount { CanUsePlan: true }) {
					ScoutStatus.Text = ChatGPTPrompt ();
					return;
				}

				if (await ChatGPTSessions.WelcomeAsync (id, cancellationToken)) {
					await MessageBox.ShowAsync (this, Localization.Settings.ScoutChatGPTWelcome, Localization.Settings.ScoutChatGPTPlan,
						MessageBoxButton.OK, MessageBoxImage.Information);
				}

				cancellationToken.ThrowIfCancellationRequested ();
			}

			ScoutStatus.Text = Localization.Settings.ScoutListing;
			var models = await client.ListModelsAsync (id, cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			showingScout = true;

			try {
				SetChatGPTModels (models, selection.Model);
			} finally {
				showingScout = false;
			}

			EditScout (cancelRequest: false);
			ScoutStatus.Text = models.Length == 0 ? Localization.Settings.ScoutChatGPTNoModels : Localization.Settings.ScoutChatGPTChoose;

			if (models.Length > 0 && ChatGPTModels.IsEffectivelyVisible)
				ChatGPTModels.IsDropDownOpen = true;
		}
	}
}
