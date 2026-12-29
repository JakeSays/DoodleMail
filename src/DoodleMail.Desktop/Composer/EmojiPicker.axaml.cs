// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers all emoji by category and by search.
	/// </summary>
	/// <remarks>
	/// <see cref="EmojiPainter.Load"/> must have loaded the font. The picker stays open after a choice, so its owner decides where the focus goes.
	/// </remarks>
	internal sealed partial class EmojiPicker : UserControl
	{
		EmojiEntry[] catalog = [];
		EmojiEntry? category;

		/// <summary>
		/// Creates a picker without any emoji.
		/// </summary>
		public EmojiPicker ()
		{
			InitializeComponent ();

			Search.AddHandler (KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
			Results.AddHandler (KeyDownEvent, OnResultsKeyDown, RoutingStrategies.Tunnel);
			Results.AddHandler (PointerReleasedEvent, OnResultsPointerReleased, RoutingStrategies.Bubble, true);
		}

		/// <summary>
		/// Occurs when the user clicks an emoji, or presses Enter or the space bar on it.
		/// </summary>
		internal event EventHandler<EmojiEntry>? EmojiChosen;

		/// <summary>
		/// Displays the catalog, and starts with its first category.
		/// </summary>
		/// <param name="entries">All emoji, in which each group is contiguous.</param>
		internal void SetCatalog (EmojiEntry[] entries)
		{
			catalog = entries;
			Categories.ItemsSource = entries.DistinctBy (entry => entry.Group).ToArray ();
			Categories.SelectedIndex = 0;
		}

		/// <summary>
		/// Puts the keyboard focus into the search field.
		/// </summary>
		internal void FocusSearch ()
		{
			// The field only exists after the first layout, which has not happened yet if the owner has just made the picker visible.
			UpdateLayout ();
			Search.Focus ();
		}

		void OnSearchChanged (object? sender, TextChangedEventArgs e)
		{
			// A search covers all categories.
			Categories.SelectedItem = string.IsNullOrWhiteSpace (Search.Text) ? category : null;
			ShowResults ();
		}

		void OnCategoryChanged (object? sender, SelectionChangedEventArgs e)
		{
			if (Categories.SelectedItem is not EmojiEntry first)
				return;

			category = first;
			Search.Text = string.Empty;
			ShowResults ();
		}

		void ShowResults ()
		{
			var words = (Search.Text ?? string.Empty).Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
			var entries = Array.FindAll (catalog, entry => words.Length > 0 ? entry.Matches (words) : entry.Group == category?.Group);

			if (words.Length == 0)
				Heading.Text = category?.Group;
			else
				Heading.Text = entries.Length > 0 ? string.Format (Localization.Composer.EmojiSearchResults, entries.Length) : Localization.Composer.NoEmojiFound;

			Results.ItemsSource = entries;

			if (Results.Scroll is { } scroll)
				scroll.Offset = default;
		}

		void OnSearchKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.Key != Key.Down || e.KeyModifiers != KeyModifiers.None || Results.ItemCount == 0)
				return;

			e.Handled = true;
			Results.ScrollIntoView (0);
			Results.SelectedIndex = 0;
			Results.ContainerFromIndex (0)?.Focus (NavigationMethod.Directional);
		}

		void OnResultsKeyDown (object? sender, KeyEventArgs e)
		{
			if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None && FindEntry (e.Source) is { DataContext: EmojiEntry entry }) {
				e.Handled = true;
				EmojiChosen?.Invoke (this, entry);
			}
		}

		void OnResultsPointerReleased (object? sender, PointerReleasedEventArgs e)
		{
			// The source is the control at which the button was pressed, so the pointer can be elsewhere by now.
			if (e.InitialPressMouseButton == MouseButton.Left && FindEntry (e.Source) is { DataContext: EmojiEntry entry } item &&
				new Rect (item.Bounds.Size).Contains (e.GetPosition (item)))
				EmojiChosen?.Invoke (this, entry);
		}

		static ListBoxItem? FindEntry (object? source)
		{
			return (source as Visual)?.FindAncestorOfType<ListBoxItem> (true);
		}
	}
}
