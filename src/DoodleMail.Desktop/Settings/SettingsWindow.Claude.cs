// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using Avalonia.Controls;

namespace DoodleMail.Desktop {
	internal partial class SettingsWindow
	{
		IReadOnlySet<string>? claudeLowEffortModels;
		Guid claudeKeyId;

		/// <summary>
		/// Gets or sets the key store used for explicit Claude requests and saved changes.
		/// </summary>
		internal ClaudeKeys ClaudeStore { get; set; } = ClaudeKeys.Shared;

		/// <summary>
		/// Gets or sets a caller-owned transport for offline Claude setup tests.
		/// </summary>
		internal HttpClient? ClaudeTransport { get; set; }

		void InitializeClaude ()
		{
			ClaudeKey.Field.IsUndoEnabled = false;
			ClaudeKey.Field.PropertyChanged += (_, e) => {
				if (showingScout || e.Property != TextBox.TextProperty)
					return;

				showingScout = true;

				try {
					if (ClaudeKey.Password.Length == 0)
						ShowClaude (savedScout);
					else
						SetClaudeModels (Guid.NewGuid (), [], null);
				} finally {
					showingScout = false;
				}

				EditScout ();
			};
			ClaudeModels.SelectionChanged += (_, _) => {
				if (!showingScout)
					EditScout ();
			};
		}

		void SetClaudeModels (Guid id, string[] models, string? model, IReadOnlySet<string>? lowEffortModels = null)
		{
			claudeKeyId = id;
			claudeLowEffortModels = lowEffortModels;
			ClaudeModels.ItemsSource = models;
			ClaudeModels.IsEnabled = models.Length > 0;
			ClaudeModels.SelectedItem = models.Contains (model) ? model : null;
		}

		void ShowClaude (ScoutConnection? selection)
		{
			ClaudeKey.Clear ();

			if (selection?.ClaudeKeyId is { } id && id != Guid.Empty && ClaudeStore.Exists (id)) {
				ClaudeKey.Field.PlaceholderText = Localization.Settings.ScoutClaudeSaved;
				SetClaudeModels (id, selection.IsConfigured ? [selection.Model] : [], selection.Model,
					selection.SupportsLowEffort ? new HashSet<string> { selection.Model } : null);
			} else {
				ClaudeKey.Field.PlaceholderText = null;
				SetClaudeModels (Guid.Empty, [], null);

				if (selection?.ClaudeKeyId is { } missing && missing != Guid.Empty)
					ScoutStatus.Text = Localization.Settings.ScoutClaudeStorage;
			}
		}

		void ApplyScout (ScoutConnection? selection)
		{
			var previous = savedScout?.ClaudeKeyId;

			savedScout = selection;

			if (selection?.ClaudeKeyId != null)
				ShowScout (selection);

			if (previous is { } id && id != selection?.ClaudeKeyId) {
				try {
					ClaudeStore.Remove (id);
				} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
					System.Diagnostics.Trace.TraceWarning ("Could not remove the previous Claude key ({0}).", ex.GetType ().Name);
					ScoutStatus.Text = Localization.Settings.ScoutClaudeRemoveFailed;
				}
			}
		}

		bool ValidateClaude (ScoutConnection selection, bool requireModel)
		{
			if (claudeKeyId == Guid.Empty || (claudeKeyId != savedScout?.ClaudeKeyId && !ClaudeClient.ValidKey (ClaudeKey.Password.Trim ()))) {
				ScoutStatus.Text = Localization.Settings.ScoutClaudeEnterKey;
				ClaudeKey.Focus ();
				return false;
			}

			if (!requireModel || selection.IsConfigured)
				return true;

			ScoutStatus.Text = Localization.Settings.ScoutClaudeChoose;
			(ClaudeModels.IsEnabled ? (Control) ClaudeModels : ClaudeList).Focus ();

			return false;
		}

		async Task RequestClaudeAsync (bool test, Guid id, string model, CancellationToken cancellationToken)
		{
			var key = id == savedScout?.ClaudeKeyId ? ClaudeStore.Read (id) : ClaudeKey.Password.Trim ();
			var client = new ClaudeClient (key, ClaudeTransport);

			if (test) {
				await client.CompleteAsync (model, [], "Reply with just the word OK.", null, null, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				ScoutStatus.Text = Localization.Settings.ScoutTestSucceeded;
				return;
			}

			var models = await client.ListModelsAsync (cancellationToken);

			cancellationToken.ThrowIfCancellationRequested ();
			showingScout = true;

			try {
				SetClaudeModels (id, models, model, client.LowEffortModels);
			} finally {
				showingScout = false;
			}

			EditScout (cancelRequest: false);
			ScoutStatus.Text = models.Length == 0 ? Localization.Settings.ScoutClaudeNoModels : Localization.Settings.ScoutClaudeChoose;

			if (models.Length > 0 && ClaudeModels.IsEffectivelyVisible)
				ClaudeModels.IsDropDownOpen = true;
		}
	}
}
