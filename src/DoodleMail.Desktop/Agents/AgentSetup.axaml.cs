// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers per-user setup independently of the mail access switch and active connection grants.
	/// </summary>
	internal partial class AgentSetup : UserControl
	{
		/// <summary>
		/// Pairs one assistant's displayed state with the profile snapshot used to confirm changes.
		/// </summary>
		/// <param name="Client">The assistant and its shared profile.</param>
		/// <param name="Status">The local setup state, independent of live sessions.</param>
		/// <param name="Action">The setup action, or null when none is available.</param>
		/// <param name="Registration">The inspected profile, if managed by Doodle Mail.</param>
		internal sealed record AssistantRow (AgentClient Client, string Status, string? Action = null, AgentRegistration? Registration = null)
		{
			/// <summary>
			/// Gets whether this entry can be removed without losing custom settings.
			/// </summary>
			public bool CanRemove => Registration?.CanRemove == true;

			/// <summary>
			/// Identifies the assistant to screen readers when several rows offer the same action.
			/// </summary>
			public string? ActionName => Action == null ? null : $"{Action}: {Client.Name}";
		}

		static string MissingBridge => Localization.Agents.TheBridgeIsMissingReinstallDoodleMailOr;
		readonly Func<IEnumerable<AgentClient>> discover;
		readonly string bridge;
		int refresh;

		/// <summary>
		/// Creates the assistant list without inspecting any user profiles.
		/// </summary>
		public AgentSetup () : this (AgentClient.Bridge, AgentClient.Discover)
		{
		}

		/// <summary>
		/// Uses the specified executable and profile discovery function for this list.
		/// </summary>
		internal AgentSetup (string bridge, Func<IEnumerable<AgentClient>> discover)
		{
			this.bridge = bridge;
			this.discover = discover;
			InitializeComponent ();
			Clients.SizeChanged += (_, e) => Clients.Classes.Set ("compact", e.NewSize.Width < 360);
		}

		/// <summary>
		/// Redetects applications and reads each profile off the UI thread. Only the latest refresh updates the list.
		/// </summary>
		internal Task RefreshAsync () => IsEnabled ? LoadRowsAsync () : Task.CompletedTask;

		async Task LoadRowsAsync ()
		{
			int request = ++refresh;
			bool available = File.Exists (bridge);

			Copy.IsEnabled = available;
			Command.Text = available ? bridge : MissingBridge;
			Feedback.Text = Clients.Items.Count == 0 ? Localization.Agents.CheckingSetup : null;

			var rows = await Task.Run (() => discover ().OrderByDescending (client => client.Detected)
				.Select (client => Inspect (client, available)).ToArray ());

			if (request != refresh)
				return;

			Clients.ItemsSource = rows;
			Feedback.Text = null;
		}

		async void OnRefresh (object? sender, RoutedEventArgs e) => await RefreshAsync ();

		AssistantRow Inspect (AgentClient client, bool available)
		{
			if (!client.Detected)
				return new AssistantRow (client, Localization.Agents.NotDetected);

			if (client.Profile == null)
				return File.Exists (AgentClient.Bundle) ?
					new AssistantRow (client, Localization.Agents.ManagedInClaudesExtensionsSettings, Localization.Agents.OpenInClaude) :
					new AssistantRow (client, Localization.Agents.TheClaudeExtensionIsMissingUseManualSetup);

			try {
				var snapshot = new AgentRegistration (client.Profile, bridge);

				if (!available)
					return new AssistantRow (client, MissingBridge, Registration: snapshot);
				if (snapshot.Configured)
					return new AssistantRow (client, snapshot.CanRemove ? Localization.Agents.Configured : Localization.Agents.ConfiguredManageThisCustomEntryInTheApp, Registration: snapshot);
				if (snapshot.CanConnect)
					return snapshot.CanRemove ?
						new AssistantRow (client, Localization.Agents.ConfiguredForADifferentDoodleMailInstallation, Localization.Agents.Repair, snapshot) :
						new AssistantRow (client, Localization.Agents.NotConfigured, Localization.Agents.Connect, snapshot);

				return new AssistantRow (client, Localization.Agents.AnExistingEntryMayConflictWithDoodleMail);
			} catch (Exception ex) when (IsProfileError (ex)) {
				return new AssistantRow (client, string.Format (Localization.Agents.CannotCheckSetup, ex.Message));
			}
		}

		static bool IsProfileError (Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;

		async void OnConnect (object? sender, RoutedEventArgs e) => await ChangeAsync (sender, false);

		async void OnRemove (object? sender, RoutedEventArgs e) => await ChangeAsync (sender, true);

		async Task ChangeAsync (object? sender, bool remove)
		{
			if (sender is not Button { DataContext: AssistantRow row } || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			var client = row.Client;

			if (client.Profile == null) {
				Feedback.Text = DesktopLauncher.Open (AgentClient.Bundle) ?
					Localization.Agents.FinishInstallationInClaudeDesktopThenRestartClaude :
					string.Format (Localization.Agents.OpenThisFileFromClaudesExtensionsSettings, AgentClient.Bundle);
				return;
			}

			if (row.Registration is not { } snapshot)
				return;

			string question = remove ? string.Format (Localization.Agents.RemoveDoodleMailFromPrompt, client) :
				snapshot.CanRemove ? string.Format (Localization.Agents.UpdateTheDoodleMailCommandFor, client) : string.Format (Localization.Agents.ConnectDoodleMailTo, client);
			string detail = remove ? Localization.Agents.ThisDoesNotEndCurrentSessionsToRevoke :
				string.Format (Localization.Agents.TheAssistantCanRunThisCommandToRequest, bridge);
			string feedback;

			// Returning from the confirmation dialog also activates Settings.
			refresh++;
			IsEnabled = false;

			try {
				if (await MessageBox.ShowAsync (owner, string.Format (Localization.Agents.ChangesTakeEffectImmediatelyIn, question, detail, client.Profile),
					Localization.Agents.AgentAccess, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				try {
					await Task.Run (() => snapshot.Save (remove));
					feedback = string.Format (Localization.Agents.RestartToApplyTheChange, client.Name);
				} catch (Exception ex) when (IsProfileError (ex)) {
					feedback = string.Format (Localization.Agents.CannotChangeSetupFor, client.Name, ex.Message);
				}

				await LoadRowsAsync ();
				Feedback.Text = feedback;
			} finally {
				IsEnabled = true;
			}
		}

		void OnGetApp (object? sender, RoutedEventArgs e)
		{
			if (sender is Button { DataContext: AssistantRow row })
				Feedback.Text = DesktopLauncher.Open (row.Client.Download) ? Localization.Agents.ReturnToSettingsAfterInstallingTheApp : string.Format (Localization.Agents.OpenInYourBrowser, row.Client.Download);
		}

		async void OnCopy (object? sender, RoutedEventArgs e)
		{
			try {
				var clipboard = TopLevel.GetTopLevel (this)?.Clipboard ?? throw new NotSupportedException (Localization.Agents.TheClipboardIsUnavailable);

				await clipboard.SetTextAsync (Command.Text);
				Feedback.Text = Localization.Agents.CommandCopied;
			} catch (Exception ex) when (ex is ExternalException or NotSupportedException or InvalidOperationException or IOException) {
				Feedback.Text = string.Format (Localization.Agents.CannotCopyTheCommand, ex.Message);
			}
		}
	}
}
