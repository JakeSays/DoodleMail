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
		readonly Func<IEnumerable<AgentClient>> discover;
		readonly string bridge;
		AgentRegistration? registration;
		int selection;

		/// <summary>
		/// Creates the assistant picker without inspecting any user profiles.
		/// </summary>
		public AgentSetup () : this (AgentClient.Bridge, AgentClient.Discover)
		{
		}

		/// <summary>
		/// Uses the specified executable and profile discovery function for this picker.
		/// </summary>
		internal AgentSetup (string bridge, Func<IEnumerable<AgentClient>> discover)
		{
			this.bridge = bridge;
			this.discover = discover;
			InitializeComponent ();
		}

		/// <summary>
		/// Redetects applications when the user visits Agent access or requests a refresh.
		/// </summary>
		internal void Refresh ()
		{
			var selected = Clients.SelectedItem as AgentClient;
			var clients = discover ().OrderByDescending (client => client.Detected).ToArray ();

			Copy.IsEnabled = File.Exists (bridge);
			Command.Text = Copy.IsEnabled ? bridge : "The bridge is missing. Reinstall Doodle Mail or build DoodleMail.Mcp.";
			Clients.SelectedIndex = -1;
			Clients.ItemsSource = clients;
			Clients.SelectedItem = clients.FirstOrDefault (client => client.Name == selected?.Name) ?? clients.FirstOrDefault ();
		}

		void OnRefresh (object? sender, RoutedEventArgs e) => Refresh ();

		async void OnClientChanged (object? sender, SelectionChangedEventArgs e)
		{
			int request = ++selection;

			registration = null;
			Status.Text = null;
			Feedback.Text = null;
			Connect.IsVisible = Remove.IsVisible = GetApp.IsVisible = false;

			if (Clients.SelectedItem is not AgentClient client)
				return;

			var detection = client.Detected ? "Detected. " : "Not detected. ";

			GetApp.IsVisible = !client.Detected;

			if (client.Profile == null) {
				Connect.IsVisible = File.Exists (AgentClient.Bundle);
				Connect.Content = "Open in Claude";
				Status.Text = detection + (Connect.IsVisible ?
					"Review the extension in Claude Desktop. Check, update or remove it in Claude's Extensions settings." :
					"The Claude extension is missing. Use manual setup or reinstall Doodle Mail.");
				return;
			}

			Status.Text = "Checking setup...";

			try {
				var snapshot = await Task.Run (() => new AgentRegistration (client.Profile, bridge));

				if (request == selection)
					ShowRegistration (snapshot, detection);
			} catch (Exception ex) when (IsProfileError (ex)) {
				if (request == selection)
					Status.Text = "Cannot check setup: " + ex.Message;
			}
		}

		void ShowRegistration (AgentRegistration snapshot, string detection)
		{
			registration = snapshot;
			Remove.IsVisible = snapshot.CanRemove;
			Connect.IsVisible = snapshot.CanConnect && Copy.IsEnabled;
			Connect.Content = snapshot.CanRemove ? "Repair" : "Connect";

			if (!Copy.IsEnabled)
				Status.Text = Command.Text;
			else if (snapshot.Configured)
				Status.Text = snapshot.CanRemove ? "Configured." : "Already configured. Manage this custom entry in the app.";
			else if (snapshot.CanRemove)
				Status.Text = "Configured for a different Doodle Mail installation. Repair to use this one.";
			else if (snapshot.CanConnect)
				Status.Text = detection + "Not configured.";
			else
				Status.Text = "An existing entry may conflict with Doodle Mail. Manage it in the app.";
		}

		static bool IsProfileError (Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException;

		async void OnChange (object? sender, RoutedEventArgs e)
		{
			if (Clients.SelectedItem is not AgentClient client || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			if (client.Profile == null) {
				Feedback.Text = DesktopLauncher.Open (AgentClient.Bundle) ?
					"Finish installation in Claude Desktop, then restart Claude." :
					$"Open this file from Claude's Extensions settings: {AgentClient.Bundle}";
				return;
			}

			if (registration is not { } snapshot)
				return;

			bool remove = sender == Remove;
			string question = remove ? $"Remove Doodle Mail from {client.Name}?" :
				snapshot.CanRemove ? $"Update the Doodle Mail command for {client.Name}?" : $"Connect Doodle Mail to {client.Name}?";
			string detail = remove ? "This does not end current sessions. To revoke permissions now, disconnect all agents." :
				$"The assistant can run this command to request access. You still decide what mail to share.\n{bridge}";

			if (await MessageBox.ShowAsync (owner, $"{question}\n\n{detail}\n\nChanges take effect immediately in:\n{client.Profile}",
				"Agent access", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
				return;

			IsEnabled = false;

			try {
				await Task.Run (() => snapshot.Save (remove));
				Refresh ();
				Feedback.Text = (remove ? "Removed." : "Configured.") + " Restart the assistant to apply the change.";
			} catch (Exception ex) when (IsProfileError (ex)) {
				Refresh ();
				Feedback.Text = "Cannot change setup: " + ex.Message;
			} finally {
				IsEnabled = true;
			}
		}

		void OnGetApp (object? sender, RoutedEventArgs e)
		{
			if (Clients.SelectedItem is AgentClient client)
				Feedback.Text = DesktopLauncher.Open (client.Download) ? "After installing the app, select Refresh." : $"Open {client.Download} in your browser.";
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
