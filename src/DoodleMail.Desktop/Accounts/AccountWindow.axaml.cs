// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;
using MailKit;
using MailKit.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Identity.Client;
using TlsAuthenticationException = System.Security.Authentication.AuthenticationException;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Guides the user through adding an account or reconnecting an existing one.
	/// </summary>
	/// <remarks>
	/// A new account starts with address discovery. An existing account skips address entry
	/// and offers to reconnect; closing either dialog cancels its pending work.
	/// </remarks>
	internal partial class AccountWindow : Window
	{
		readonly AccountBook book;

		/// <summary>
		/// Gets or initializes the reader connection offered to the sign-in operation.
		/// </summary>
		/// <remarks>
		/// Supplying the main window's connection lets sign-in use the same reader session.
		/// </remarks>
		/// <value>The shared reader connection, or null when none was supplied.</value>
		internal ReaderConnection? ReaderConnection { get; init; }

		readonly LocalStore archive;
		readonly MailAccount? existing;
		readonly CancellationTokenSource stop = new CancellationTokenSource ();

		/// <summary>
		/// Gets the account returned by successful sign-in.
		/// </summary>
		/// <remarks>
		/// Read this result after the wizard has accepted the account.
		/// </remarks>
		/// <value>The connected profile, or null before a successful connection.</value>
		internal MailAccount? Connected { get; private set; }

		/// <summary>
		/// Gets the on-demand retrieval, including messages filed before a canceled reconnect.
		/// </summary>
		internal PopDownload? Download { get; private set; }

		/// <summary>
		/// Gets the pending reconnect so the owner can wait for a canceled download to release the archive.
		/// </summary>
		internal Task Reconnect { get; private set; } = Task.CompletedTask;

		/// <summary>
		/// Gets the mailbox count reported during sign-in.
		/// </summary>
		/// <remarks>
		/// This is the reported total, not the length of the initial page.
		/// </remarks>
		/// <value>The reported count, initially zero.</value>
		internal int MessageCount { get; private set; }

		/// <summary>
		/// Gets the initial inbox rows returned during sign-in.
		/// </summary>
		/// <remarks>
		/// Callers can display these rows without requesting the first page again.
		/// </remarks>
		/// <value>The initial page, or null if sign-in supplied none.</value>
		internal InboxRow[]? InboxPage { get; private set; }

		/// <summary>
		/// Prepares the account wizard for address entry or for reconnecting a saved account.
		/// </summary>
		/// <remarks>
		/// Reconnect mode skips address entry; closing the window cancels an outstanding connection attempt.
		/// </remarks>
		/// <param name="book">The account database to use.</param>
		/// <param name="archive">The local store for downloaded messages.</param>
		/// <param name="existing">The account to reconnect, or null to add an account.</param>
		public AccountWindow (AccountBook book, LocalStore archive, MailAccount? existing = null)
		{
			InitializeComponent ();
			Servers.FieldChanged += OnWizardChanged;
			this.book = book;
			this.archive = archive;
			this.existing = existing;

			if (existing != null) {
				Continue.IsVisible = false;
				AddressPage.IsVisible = false;
				EditFolders.IsVisible = existing.Provider != MailHost.Pop3;
				DownloadPop.IsVisible = existing.Provider == MailHost.Pop3;
				Info.Text = string.Format (Localization.Accounts.ReconnectToAndCheckTheInbox, existing.Label);
			} else {
				Title = Localization.Accounts.AddAccount;
				Connect.IsVisible = false;
				Opened += (_, _) => Email.Focus ();
			}

			Closed += (_, _) => stop.Cancel ();
		}

		void OnCancel (object? sender, RoutedEventArgs e)
		{
			Close (false);
		}

		Task<MailAccount?> ChooseFolders (MailAccount account, FolderChoices choices)
		{
			return FolderWindow.Review (this, account, choices);
		}

		async void OnConnect (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("AccountWindow.Connect");
			ClearError ();
			if (existing == null)
				return;

			Connect.IsEnabled = false;
			Info.Text = Localization.Accounts.ConnectingSecurely;

			try {
				Reconnect = ConnectAccountAsync (existing, string.Empty);
				await Reconnect;
			} finally {
				Connect.IsEnabled = true;
			}
		}

		async void OnOpenImapHelp (object? sender, RoutedEventArgs e)
		{
			e.Handled = true;

			if ((sender as Control)?.Tag is string url && !DesktopLauncher.Open (url))
				await MessageBox.ShowAsync (this, Localization.Accounts.CannotOpenTheHelpPageInAWeb, Title ?? string.Empty, MessageBoxButton.OK, MessageBoxImage.Error);
		}

		async Task ConnectAccountAsync (MailAccount account, string password)
		{
			try {
				Download = existing?.Provider == MailHost.Pop3 && DownloadPop.IsChecked == true ? new PopDownload (archive) : null;
				(Connected, MessageCount, InboxPage) = await AccountSignIn.ConnectAsync (book, account, password, existing != null,
					!account.FoldersConfigured || EditFolders.IsChecked == true ? ChooseFolders : null,
					Download, stop.Token, connection: ReaderConnection);

				if (IsVisible)
					Close (true);
			} catch (OperationCanceledException) {
				Info.Text = Localization.Accounts.SignInCanceled;
			} catch (InvalidOperationException ex) {
				SetErrorText (ex.Message);
			} catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) {
				SetErrorText (Localization.Accounts.ThisMailboxIsAlreadyInYourAccountList);
			} catch (AuthenticationException) when (account.Provider == MailHost.Microsoft365) {
				Info.Text = Localization.Accounts.MicrosoftsIMAPServerRejectedTheSignInCheck;
				MicrosoftImapHelp.IsVisible = true;
			} catch (AuthenticationException) when (account.Provider == MailHost.Gmail) {
				Info.Text = Localization.Accounts.GmailsIMAPServerRejectedTheSignIn;
				GmailImapHelp.IsVisible = true;
			} catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException or MsalException or GoogleTokenException or
				AuthenticationException or SslHandshakeException or TimeoutException or TlsAuthenticationException or CommandException or ProtocolException or
				CryptographicException or SqliteException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException or FormatException or HttpListenerException or Win32Exception) {
				SetErrorText (string.Format (Localization.Accounts.CouldNotConnectCheckTheAccountAppRegistration, ex.GetType ().Name));
			}
		}
	}
}
