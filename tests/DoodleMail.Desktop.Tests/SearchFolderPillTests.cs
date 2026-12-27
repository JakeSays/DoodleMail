// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class SearchFolderPillTests
	{
		[AvaloniaTest]
		public void FolderLabelsFollowTheScopeEvenWhenOnlyOneFolderHasMatches ()
		{
			CheckLabels (true, 940, PreviewLayout.Inline);
			CheckLabels (false, 340, PreviewLayout.OneLine);
			CheckLabels (false, 340, PreviewLayout.TwoLines);
			CheckLabels (true, 560, PreviewLayout.Off);
		}

		static void CheckLabels (bool table, int width, PreviewLayout layout)
		{
			var app = (App) Application.Current!;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993) { Description = "Work" };
			var folder = new Location (Destination.Account, account, "Projects/Invoices");
			var inbox = new Location (Destination.Account, account);
			var entry = new ArchiveRow (1, Guid.CreateVersion7 (), "Order", "Pat") { Preview = new string ('x', 200) };
			var hit = new SearchHit (folder, "Work › Projects › Invoices", entry, null);
			var list = new MessageListView ();
			var window = new Window { Content = list, Width = width, Height = 420 };

			try {
				app.ApplyListDensity (ListDensity.Medium);
				app.ApplyPreviewLayout (layout);
				list.SetLayout (table);
				list.ItemsSource = new[] { entry };
				window.Show ();
				window.UpdateLayout ();

				var height = list.Messages.ContainerFromIndex (0)!.Bounds.Height;
				var pill = ShowHit (list, hit, [folder, inbox]);

				Assert.That (pill.IsVisible, Is.True);
				Assert.That (((TextBlock) pill.Child!).Text, Is.EqualTo ("Invoices"));
				Assert.That (ToolTip.GetTip (pill), Is.EqualTo (hit.Path));
				Assert.That (list.Messages.ContainerFromIndex (0)!.Bounds.Height, Is.EqualTo (height));

				pill = ShowHit (list, hit, [folder, new Location (Destination.Inbox)]);
				var column = pill.GetVisualParent ()!;
				var preview = column.GetVisualChildren ().OfType<SearchTextBlock> ().Single (block => block.Classes.Contains ("snippet"));

				Assert.That (((TextBlock) pill.Child!).Text, Is.EqualTo ("Work › Invoices"));
				Assert.That (AutomationProperties.GetName (pill.Child!), Is.EqualTo (hit.Path));
				Assert.That (pill.Bounds.Width, Is.Positive.And.LessThanOrEqualTo (column.Bounds.Width / 3 + 1));
				Assert.That (pill.Bounds.Right, Is.EqualTo (column.Bounds.Width).Within (1));
				Assert.That (list.Messages.ContainerFromIndex (0)!.Bounds.Height, Is.EqualTo (height));

				if (layout == PreviewLayout.Inline)
					Assert.That (preview.Bounds.Right, Is.LessThan (pill.Bounds.Left));
				else if (layout != PreviewLayout.Off)
					Assert.That (preview.Bounds.Width, Is.EqualTo (column.Bounds.Width).Within (1));

				pill = ShowHit (list, hit, [folder]);
				Assert.That (pill.IsVisible, Is.False);
				Assert.That (list.Messages.ContainerFromIndex (0)!.Bounds.Height, Is.EqualTo (height));
			} finally {
				window.Close ();
			}
		}

		static Border ShowHit (MessageListView list, SearchHit hit, Location[] folders)
		{
			list.SetSearchFolders (folders, folder => folder == hit.Folder ? "Invoices" : "Inbox");
			list.ShowSearchHits ([hit]);
			list.UpdateLayout ();

			return list.Messages.ContainerFromIndex (0)!.GetVisualDescendants ().OfType<Border> ().Single (border => border.Classes.Contains ("folderPill"));
		}
	}
}
