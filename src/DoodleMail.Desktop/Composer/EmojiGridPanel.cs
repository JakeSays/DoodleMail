// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Arranges the items of a list in equal cells, and only creates the cells that are visible.
	/// </summary>
	/// <remarks>
	/// The number of columns follows the width. The arrow keys, Home and End move in the grid.
	/// </remarks>
	internal sealed class EmojiGridPanel : VirtualizingPanel
	{
		const double MinCellWidth = 38;
		const double CellHeight = 41;

		readonly Dictionary<int, Control> cells = [];
		readonly Stack<Control> unused = [];
		Rect viewport;
		int columns = 1;
		int target = -1;
		bool measuring;

		/// <summary>
		/// Creates an empty grid.
		/// </summary>
		public EmojiGridPanel ()
		{
			EffectiveViewportChanged += OnEffectiveViewportChanged;
		}

		/// <summary>
		/// Creates the visible cells and calculates the height of the whole grid.
		/// </summary>
		/// <param name="availableSize">The width for the cells. The height is unlimited in a scrolling list.</param>
		/// <returns>The size of all rows, including those that are not visible.</returns>
		protected override Size MeasureOverride (Size availableSize)
		{
			double width = double.IsFinite (availableSize.Width) ? Math.Max (availableSize.Width, MinCellWidth) : MinCellWidth;

			columns = (int) (width / MinCellWidth);
			measuring = true;

			var (first, end) = FindVisibleItems ();

			foreach (int index in cells.Keys.ToArray ()) {
				// The list still needs the cell with the keyboard focus, even if it is not visible.
				if ((index < first || index >= end) && index != target && KeyboardNavigation.GetTabOnceActiveElement (ItemsControl!) != cells[index])
					Remove (index);
			}

			for (int index = first; index < end; index++)
				Create (index);

			foreach (var cell in cells.Values)
				cell.Measure (new Size (width / columns, CellHeight));

			measuring = false;

			return new Size (width, (Items.Count + columns - 1) / columns * CellHeight);
		}

		/// <summary>
		/// Puts each existing cell in its place.
		/// </summary>
		/// <param name="finalSize">The size of the whole grid.</param>
		/// <returns>The same size.</returns>
		protected override Size ArrangeOverride (Size finalSize)
		{
			foreach (var (index, cell) in cells)
				cell.Arrange (FindPlace (index, finalSize.Width));

			return finalSize;
		}

		/// <summary>
		/// Starts again with a new set of items.
		/// </summary>
		/// <param name="items">The current items.</param>
		/// <param name="e">The change, which is not used because the picker always replaces all items.</param>
		protected override void OnItemsChanged (IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
		{
			foreach (int index in cells.Keys.ToArray ())
				Remove (index);

			InvalidateMeasure ();
		}

		/// <summary>
		/// Scrolls until an item is visible.
		/// </summary>
		/// <param name="index">The index of the item.</param>
		/// <returns>The cell of the item, or null if the item does not exist or the grid is not visible.</returns>
		protected override Control? ScrollIntoView (int index)
		{
			if (measuring || index < 0 || index >= Items.Count || !IsEffectivelyVisible)
				return null;

			target = index;
			InvalidateMeasure ();
			UpdateLayout ();
			this.BringIntoView (FindPlace (index, Bounds.Width));
			UpdateLayout ();
			target = -1;

			return cells.GetValueOrDefault (index);
		}

		/// <summary>
		/// Finds the cell of an item.
		/// </summary>
		/// <param name="index">The index of the item.</param>
		/// <returns>The cell, or null if the item is not visible.</returns>
		protected override Control? ContainerFromIndex (int index)
		{
			return cells.GetValueOrDefault (index);
		}

		/// <summary>
		/// Finds the item of a cell.
		/// </summary>
		/// <param name="container">The cell.</param>
		/// <returns>The index of the item, or -1 for another control.</returns>
		protected override int IndexFromContainer (Control container)
		{
			foreach (var (index, cell) in cells) {
				if (cell == container)
					return index;
			}

			return -1;
		}

		/// <summary>
		/// Gets the existing cells.
		/// </summary>
		/// <returns>The visible cells, and the one with the keyboard focus.</returns>
		protected override IEnumerable<Control> GetRealizedContainers ()
		{
			return cells.Values;
		}

		/// <summary>
		/// Finds the next cell for a key and makes it visible.
		/// </summary>
		/// <param name="direction">The direction of the movement.</param>
		/// <param name="from">The cell at which the movement starts.</param>
		/// <param name="wrap">Not used, because the movement always ends at the first and the last item.</param>
		/// <returns>The new cell, or null if there is no movement.</returns>
		protected override IInputElement? GetControl (NavigationDirection direction, IInputElement? from, bool wrap)
		{
			int count = Items.Count;
			int current = from is Control cell ? IndexFromContainer (cell) : -1;

			if (count == 0 || (current < 0 && direction is not (NavigationDirection.First or NavigationDirection.Last)))
				return null;

			// A step to a shorter last row ends at the last item. In the last row itself, there is no step down.
			int lastRow = (count - 1) / columns * columns;
			int next = direction switch {
				NavigationDirection.First => 0,
				NavigationDirection.Last => count - 1,
				NavigationDirection.Previous or NavigationDirection.Left => current - 1,
				NavigationDirection.Next or NavigationDirection.Right => current + 1,
				NavigationDirection.Up => current - columns,
				NavigationDirection.Down => current < lastRow ? Math.Min (current + columns, count - 1) : current,
				_ => current
			};

			return next == current || next < 0 || next >= count ? null : ScrollIntoView (next);
		}

		void OnEffectiveViewportChanged (object? sender, EffectiveViewportChangedEventArgs e)
		{
			var visible = FindVisibleItems ();

			viewport = e.EffectiveViewport;

			if (FindVisibleItems () != visible)
				InvalidateMeasure ();
		}

		/// <summary>
		/// Finds the items in the visible rows, with one more row on each side.
		/// </summary>
		/// <returns>The first index, and the index after the last one.</returns>
		(int First, int End) FindVisibleItems ()
		{
			int first = Math.Max (0, (int) Math.Floor (viewport.Top / CellHeight) - 1) * columns;
			int end = Math.Max (0, (int) Math.Ceiling (viewport.Bottom / CellHeight) + 1) * columns;

			return (first, Math.Min (end, Items.Count));
		}

		Rect FindPlace (int index, double width)
		{
			double cellWidth = width / columns;

			return new Rect (index % columns * cellWidth, index / columns * CellHeight, cellWidth, CellHeight);
		}

		void Create (int index)
		{
			if (cells.ContainsKey (index))
				return;

			var generator = ItemContainerGenerator!;
			var item = Items[index];

			if (!unused.TryPop (out var cell))
				cell = generator.CreateContainer (item, index, null);

			// The list may look for the cell while it prepares it.
			cells.Add (index, cell);
			generator.PrepareItemContainer (cell, item, index);
			AddInternalChild (cell);
			generator.ItemContainerPrepared (cell, item, index);
		}

		void Remove (int index)
		{
			if (!cells.Remove (index, out var cell))
				return;

			ItemContainerGenerator!.ClearItemContainer (cell);
			RemoveInternalChild (cell);
			unused.Push (cell);
		}
	}
}
