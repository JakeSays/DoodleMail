// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Asks about the current request with no accounts preselected. Additional permissions
	/// are opt-in for this connection only. Closing the window denies the request.
	/// </summary>
	internal partial class AgentConsentWindow : Window
	{
		readonly Dictionary<CheckBox, AgentPermissions> permissions;
		readonly HashSet<string> selected = [];
		AgentPermissions required;

		/// <summary>
		/// Creates the permission dialog with denial as the initial focus.
		/// </summary>
		public AgentConsentWindow ()
		{
			InitializeComponent ();
			permissions = new Dictionary<CheckBox, AgentPermissions> {
				[Search] = AgentPermissions.Search,
				[ReadMessages] = AgentPermissions.ReadMessages,
				[ReadConversations] = AgentPermissions.ReadConversations,
				[OpenMessages] = AgentPermissions.OpenMessages
			};

			Opened += (_, _) => Deny.Focus ();
			Deny.Click += (_, _) => Close ();
			Allow.Click += (_, _) => {
				bool remember = Connection.IsChecked == true;

				Close (new AgentGrant (selected, remember ? SelectedPermissions () : required, remember));
			};

			ShowAccounts.Click += (_, _) => {
				Accounts.IsVisible = !Accounts.IsVisible;
				ShowAccounts.Content = Accounts.IsVisible ? Localization.Agents.HideAccounts : Localization.Agents.ShowAccounts;
			};
			AllAccounts.Click += (_, _) => {
				bool check = selected.Count != Accounts.Children.Count;

				foreach (var choice in Accounts.Children.Cast<CheckBox> ())
					choice.IsChecked = check;
			};

			Connection.IsCheckedChanged += (_, _) => UpdatePermissions ();
			AllPermissions.Click += (_, _) => {
				bool check = SelectedPermissions () != AgentPermissions.All;

				foreach (var choice in permissions.Keys) {
					if (choice.IsEnabled)
						choice.IsChecked = check;
				}
			};

			foreach (var choice in permissions.Keys)
				choice.IsCheckedChanged += (_, _) => UpdatePermissionSummary ();
		}

		void UpdateAccounts ()
		{
			int count = Accounts.Children.Count;
			bool partial = selected.Count > 0 && selected.Count < count;

			AllAccounts.Content = partial ? string.Format (Localization.Agents.OfAccounts, selected.Count, count) : string.Format (Localization.Agents.AllAccounts, count);
			AllAccounts.IsChecked = partial ? null : selected.Count == count;
			Allow.IsEnabled = selected.Count > 0;
		}

		void UpdatePermissions ()
		{
			bool remember = Connection.IsChecked == true;

			AllPermissions.IsEnabled = remember;

			foreach (var (choice, permission) in permissions) {
				choice.IsChecked = required.HasFlag (permission);
				choice.IsEnabled = remember && choice.IsChecked != true;
			}

			UpdatePermissionSummary ();
		}

		AgentPermissions SelectedPermissions ()
		{
			var result = required;

			foreach (var (choice, permission) in permissions) {
				if (choice.IsChecked == true)
					result |= permission;
			}

			return result;
		}

		void UpdatePermissionSummary ()
		{
			var current = SelectedPermissions ();

			AllPermissions.IsChecked = current == required ? false : current == AgentPermissions.All ? true : null;
		}

		/// <summary>
		/// Shows the unverified client label separately from the desktop-defined action and account choices.
		/// </summary>
		internal async Task<AgentGrant?> AskAsync (Window owner, string name, AgentRequest request, string? detail,
			Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			var label = new string (name.Where (c => char.IsAsciiLetterOrDigit (c) || " ._-".Contains (c)).ToArray ());

			Client.Text = string.Format (Localization.Agents.ReportedNameNotVerified, label);
			Permission.Text = request.Description;
			Details.IsVisible = detail != null;
			Detail.Text = detail;
			required = request.Required;
			UpdatePermissions ();

			AccountSummary.IsVisible = accounts.Count > 1;
			Accounts.IsVisible = !AccountSummary.IsVisible;

			foreach (var (id, account) in accounts) {
				var choice = new CheckBox { Content = new TextBlock { Text = account, TextWrapping = Avalonia.Media.TextWrapping.Wrap } };

				choice.IsCheckedChanged += (_, _) => {
					if (choice.IsChecked == true)
						selected.Add (id);
					else
						selected.Remove (id);

					UpdateAccounts ();
				};

				Accounts.Children.Add (choice);
			}

			UpdateAccounts ();

			using var registration = cancellationToken.Register (() => Dispatcher.UIThread.Post (() => {
				if (IsVisible)
					Close ();
			}));

			cancellationToken.ThrowIfCancellationRequested ();

			return await ShowDialog<AgentGrant?> (owner);
		}
	}
}
