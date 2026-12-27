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

		const string MissingBridge = "The bridge is missing. Reinstall Doodle Mail or build DoodleMail.Mcp.";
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
			Feedback.Text = Clients.Items.Count == 0 ? "Checking setup..." : null;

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
				return new AssistantRow (client, "Not detected");

			if (client.Profile == null)
				return File.Exists (AgentClient.Bundle) ?
					new AssistantRow (client, "Managed in Claude's Extensions settings", "Open in Claude") :
					new AssistantRow (client, "The Claude extension is missing. Use manual setup or reinstall Doodle Mail.");

			try {
				var snapshot = new AgentRegistration (client.Profile, bridge);

				if (!available)
					return new AssistantRow (client, MissingBridge, Registration: snapshot);
				if (snapshot.Configured)
					return new AssistantRow (client, snapshot.CanRemove ? "Configured" : "Configured. Manage this custom entry in the app.", Registration: snapshot);
				if (snapshot.CanConnect)
					return snapshot.CanRemove ?
						new AssistantRow (client, "Configured for a different Doodle Mail installation", "Repair", snapshot) :
						new AssistantRow (client, "Not configured", "Connect", snapshot);

				return new AssistantRow (client, "An existing entry may conflict with Doodle Mail. Manage it in the app.");
			} catch (Exception ex) when (IsProfileError (ex)) {
				return new AssistantRow (client, "Cannot check setup: " + ex.Message);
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
					"Finish installation in Claude Desktop, then restart Claude." :
					$"Open this file from Claude's Extensions settings: {AgentClient.Bundle}";
				return;
			}

			if (row.Registration is not { } snapshot)
				return;

			string question = remove ? $"Remove Doodle Mail from {client}?" :
				snapshot.CanRemove ? $"Update the Doodle Mail command for {client}?" : $"Connect Doodle Mail to {client}?";
			string detail = remove ? "This does not end current sessions. To revoke permissions now, use Disconnect all." :
				$"The assistant can run this command to request access. You still decide what mail to share.\n{bridge}";
			string feedback;

			// Returning from the confirmation dialog also activates Settings.
			refresh++;
			IsEnabled = false;

			try {
				if (await MessageBox.ShowAsync (owner, $"{question}\n\n{detail}\n\nChanges take effect immediately in:\n{client.Profile}",
					"Agent access", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
					return;

				try {
					await Task.Run (() => snapshot.Save (remove));
					feedback = $"Restart {client.Name} to apply the change.";
				} catch (Exception ex) when (IsProfileError (ex)) {
					feedback = $"Cannot change setup for {client.Name}: {ex.Message}";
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
				Feedback.Text = DesktopLauncher.Open (row.Client.Download) ? "Return to Settings after installing the app." : $"Open {row.Client.Download} in your browser.";
		}

		async void OnCopy (object? sender, RoutedEventArgs e)
		{
			try {
				var clipboard = TopLevel.GetTopLevel (this)?.Clipboard ?? throw new NotSupportedException ("The clipboard is unavailable.");

				await clipboard.SetTextAsync (Command.Text);
				Feedback.Text = "Command copied.";
			} catch (Exception ex) when (ex is ExternalException or NotSupportedException or InvalidOperationException or IOException) {
				Feedback.Text = "Cannot copy the command: " + ex.Message;
			}
		}
	}
}
