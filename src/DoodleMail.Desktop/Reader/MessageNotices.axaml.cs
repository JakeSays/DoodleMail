// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Shows the encryption and signature notices, the attachments and the picture banner between the header and body of an open message.
	/// </summary>
	/// <remarks>
	/// The control is only visible if it has something to show.
	/// </remarks>
	internal sealed partial class MessageNotices : UserControl
	{
		readonly OpenedMessage message;
		readonly Func<IReadOnlySet<string>> trustedHosts;
		bool updatePending;
		bool isExpanded = true;

		/// <summary>
		/// Creates the controls for one message.
		/// </summary>
		/// <param name="message">The open or locked message.</param>
		/// <param name="trustedHosts">Gets the current exact and wildcard image permissions.</param>
		internal MessageNotices (OpenedMessage message, Func<IReadOnlySet<string>> trustedHosts)
		{
			InitializeComponent ();

			this.message = message;
			this.trustedHosts = trustedHosts;
			EncryptionRow.IsVisible = message.Encryption != null;
			EncryptionStatus.Text = message.Encryption;
			UnlockButton.IsVisible = message.Content.IsLocked;
			SignatureRow.IsVisible = message.Signature != null;

			if (message.Signature is { } signature) {
				SignatureStatus.Text = signature.Text;
				SignatureIcon.Data = Geometry.Parse (signature.IconPath);
				SignatureIcon.Classes.Add (signature.Mark.ToString ());
			}

			Attachments.ItemsSource = message.Content.Attachments;
			AttachmentScroll.IsVisible = message.Content.Attachments.Count > 0;
			Details.IsVisible = EncryptionRow.IsVisible || SignatureRow.IsVisible || AttachmentScroll.IsVisible;

			if (message.Body is { } body)
				body.Pictures.Changed += OnPicturesChanged;

			UpdatePictures ();
		}

		/// <summary>
		/// Raised when the user wants to decrypt the locked message.
		/// </summary>
		internal event Action? UnlockRequested;

		/// <summary>
		/// Raised when the user saves an attachment.
		/// </summary>
		internal event Action<ReaderAttachment>? AttachmentSaveRequested;

		/// <summary>
		/// Raised when the user changes the permission of a host for the pictures of all messages.
		/// </summary>
		internal event Action<string>? PicturePermissionRequested;

		/// <summary>
		/// Gets or sets whether the message is unfolded.
		/// </summary>
		/// <value>False to hide the control together with the body.</value>
		internal bool IsExpanded {
			get { return isExpanded; }
			set {
				isExpanded = value;
				UpdateVisibility ();
			}
		}

		/// <summary>
		/// Gets the menu with the hosts of the blocked pictures.
		/// </summary>
		/// <value>The menu behind the arrow of the download button.</value>
		internal MenuFlyout PicturePermissions {
			get { return (MenuFlyout) DownloadPictures.Flyout!; }
		}

		/// <summary>
		/// Stops following the pictures of the message.
		/// </summary>
		internal void Close ()
		{
			if (message.Body is { } body)
				body.Pictures.Changed -= OnPicturesChanged;
		}

		/// <summary>
		/// Refreshes the picture banner after a download or a change of the saved permissions.
		/// </summary>
		internal void UpdatePictures ()
		{
			updatePending = false;

			var pictures = message.Body?.Pictures;
			var status = pictures?.Status ?? string.Empty;
			bool canDownload = pictures?.CanDownload == true;

			PictureBanner.IsVisible = canDownload || status.Length != 0;
			PictureStatus.Text = status.Length != 0 ? status : "Remote images were blocked to protect your privacy.";
			DownloadPictures.IsVisible = canDownload;
			UpdateVisibility ();

			if (!canDownload)
				return;

			var trusted = trustedHosts ();

			PicturePermissions.Items.Clear ();

			foreach (var host in pictures!.PermissionOptions (trusted)) {
				// An underscore in a host name is not an access key.
				var option = new MenuItem { Header = new TextBlock { Text = (trusted.Contains (host) ? "Stop allowing images from " : "Always allow images from ") + host } };

				option.Click += (_, _) => PicturePermissionRequested?.Invoke (host);
				PicturePermissions.Items.Add (option);
			}
		}

		void UpdateVisibility ()
		{
			IsVisible = isExpanded && (Details.IsVisible || PictureBanner.IsVisible);
		}

		void OnPicturesChanged ()
		{
			if (updatePending)
				return;

			// Requests for pictures arrive during the layout, which must not change this control.
			updatePending = true;
			Dispatcher.UIThread.Post (UpdatePictures);
		}

		void OnUnlock (object? sender, RoutedEventArgs e)
		{
			UnlockRequested?.Invoke ();
		}

		void OnAttachment (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageNotices.AttachmentMenu");

			if (sender is not Button { DataContext: ReaderAttachment attachment } button || message.AttachmentSource == null)
				return;

			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
			var save = new MenuItem {
				Header = Localization.Reader.SaveAs,
				Icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource ("Save") }
			};

			save.Click += (_, _) => AttachmentSaveRequested?.Invoke (attachment);

			menu.Items.Add (save);
			menu.Open (button);
		}

		void OnDownloadPictures (object? sender, RoutedEventArgs e)
		{
			message.Body?.DownloadPictures ();
		}
	}
}
