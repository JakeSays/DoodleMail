// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using Avalonia.Controls;
using HyperText.Painting.Printing;
using Tmds.DBus.Protocol;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prints through the print portal of a Linux desktop, which shows the dialog of the desktop.
	/// </summary>
	/// <remarks>
	/// The portal first asks for the printer and the paper. Its token then lets the second call print without another dialog. It accepts
	/// PDF files, so the text stays sharp in every resolution.
	/// </remarks>
	internal sealed class PortalPrinter : SystemPrinter
	{
		const string Service = "org.freedesktop.portal.Desktop";
		const string DesktopPath = "/org/freedesktop/portal/desktop";
		const string PrintInterface = "org.freedesktop.portal.Print";
		const string RequestInterface = "org.freedesktop.portal.Request";
		const uint Success = 0;
		const uint Canceled = 1;

		readonly DBusConnection connection;

		PortalPrinter (DBusConnection connection)
		{
			this.connection = connection;
		}

		/// <summary>
		/// Connects to the portal of the desktop.
		/// </summary>
		/// <param name="address">The address of the session bus, or null if there is none.</param>
		/// <returns>A task yielding the printer owned by the caller, or null if the desktop does not have a portal for printing.</returns>
		internal static async Task<PortalPrinter?> OpenAsync (string? address)
		{
			if (string.IsNullOrEmpty (address))
				return null;

			var connection = new DBusConnection (address);

			try {
				await connection.ConnectAsync ();
				await connection.CallMethodAsync (CreateVersionCall (connection));

				return new PortalPrinter (connection);
			} catch (Exception ex) when (ex is DBusExceptionBase or IOException or SocketException) {
				Trace.TraceInformation ("The desktop has no portal for printing ({0}).", ex.GetType ().Name);
				connection.Dispose ();
				return null;
			}
		}

		/// <summary>
		/// Shows the dialog of the desktop, lays out the pages for the chosen paper, and passes them on as a PDF file.
		/// </summary>
		/// <param name="owner">The window that owns the dialog.</param>
		/// <param name="request">The message and its options.</param>
		/// <param name="cancellationToken">Closes the dialog, or cancels the layout and the transfer.</param>
		/// <returns>A task yielding false if the user canceled the dialog.</returns>
		/// <exception cref="IOException">
		/// The portal could not print, or the connection to it ended.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Printing was canceled through the token.
		/// </exception>
		internal override async Task<bool> PrintAsync (Window owner, PrintRequest request, CancellationToken cancellationToken)
		{
			try {
				var parent = ParentHandle (owner);
				var (response, results) = await CallAsync (handle => CreatePrepareCall (parent, handle, request), cancellationToken);

				if (response == Canceled)
					return false;

				if (response != Success || !results.TryGetValue ("token", out var token))
					throw new IOException ("The print dialog of the desktop failed.");

				var paper = results.TryGetValue ("page-setup", out var setup) ? ReadPaper (setup.GetDictionary<string, VariantValue> ()) : null;
				var pages = await request.LayOut (paper, cancellationToken);
				var path = await Task.Run (() => WriteTemporaryPdf (pages, request.Title, cancellationToken), cancellationToken);

				try {
					(response, _) = await CallAsync (handle => CreatePrintCall (parent, handle, request.Title, path, token.GetUInt32 ()), cancellationToken);
				} finally {
					// The portal has its own handle to the file.
					File.Delete (path);
				}

				return response switch {
					Success => true,
					Canceled => false,
					_ => throw new IOException ("The desktop could not print the message.")
				};
			} catch (DBusExceptionBase ex) {
				throw new IOException (ex.Message, ex);
			}
		}

		/// <summary>
		/// Describes the paper from the print window for the dialog.
		/// </summary>
		/// <param name="options">The options from the print window.</param>
		/// <returns>The page setup in the format of the portal, with all lengths in millimeters.</returns>
		internal static Dictionary<string, VariantValue> CreatePageSetup (PrintOptions options)
		{
			const double millimeters = PaperSetup.MillimetersPerInch / PaperSetup.UnitsPerInch;
			const double margin = 10;
			var (name, label) = PaperNames.Find (options.PaperSize);

			return new Dictionary<string, VariantValue> {
				["Name"] = VariantValue.String (name),
				["DisplayName"] = VariantValue.String (label),
				["Width"] = VariantValue.Double (options.PaperSize.Width * millimeters),
				["Height"] = VariantValue.Double (options.PaperSize.Height * millimeters),
				["MarginTop"] = VariantValue.Double (margin),
				["MarginBottom"] = VariantValue.Double (margin),
				["MarginLeft"] = VariantValue.Double (margin),
				["MarginRight"] = VariantValue.Double (margin),
				["Orientation"] = VariantValue.String (Orientation (options))
			};
		}

		/// <summary>
		/// Reads the paper that the user has chosen in the dialog.
		/// </summary>
		/// <param name="setup">The page setup in the format of the portal.</param>
		/// <returns>The paper as it is printed, or null if the setup does not contain a size.</returns>
		internal static PaperSetup? ReadPaper (Dictionary<string, VariantValue> setup)
		{
			if (!setup.TryGetValue ("Width", out var width) || !setup.TryGetValue ("Height", out var height) || width.GetDouble () <= 0 || height.GetDouble () <= 0)
				return null;

			double horizontal = width.GetDouble () / PaperSetup.MillimetersPerInch * PaperSetup.UnitsPerInch;
			double vertical = height.GetDouble () / PaperSetup.MillimetersPerInch * PaperSetup.UnitsPerInch;
			bool landscape = setup.TryGetValue ("Orientation", out var orientation) && orientation.GetString ().Contains ("landscape", StringComparison.Ordinal);

			// The size is always that of the upright sheet.
			return landscape ? new PaperSetup (vertical, horizontal) : new PaperSetup (horizontal, vertical);
		}

		static string Orientation (PrintOptions options)
		{
			return options.IsLandscape ? "landscape" : "portrait";
		}

		static string ParentHandle (Window owner)
		{
			// On Wayland, the dialog has no parent, which the portal allows.
			return owner.TryGetPlatformHandle () is { HandleDescriptor: "XID" } window ? $"x11:{window.Handle:x}" : string.Empty;
		}

		static MessageBuffer CreateVersionCall (DBusConnection connection)
		{
			using var writer = connection.GetMessageWriter ();

			writer.WriteMethodCallHeader (Service, DesktopPath, "org.freedesktop.DBus.Properties", "Get", "ss");
			writer.WriteString (PrintInterface);
			writer.WriteString ("version");
			return writer.CreateMessage ();
		}

		MessageBuffer CreatePrepareCall (string parent, string handle, PrintRequest request)
		{
			using var writer = connection.GetMessageWriter ();

			writer.WriteMethodCallHeader (Service, DesktopPath, PrintInterface, "PreparePrint", "ssa{sv}a{sv}a{sv}");
			writer.WriteString (parent);
			writer.WriteString (request.Title);
			writer.WriteDictionary (new Dictionary<string, VariantValue> { ["orientation"] = VariantValue.String (Orientation (request.Options)) });
			writer.WriteDictionary (CreatePageSetup (request.Options));
			writer.WriteDictionary (new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String (handle), ["modal"] = VariantValue.Bool (true) });
			return writer.CreateMessage ();
		}

		MessageBuffer CreatePrintCall (string parent, string handle, string title, string path, uint token)
		{
			using var writer = connection.GetMessageWriter ();

			writer.WriteMethodCallHeader (Service, DesktopPath, PrintInterface, "Print", "ssha{sv}");
			writer.WriteString (parent);
			writer.WriteString (title);

			// The message closes the handle after the transfer.
			writer.WriteHandle (File.OpenHandle (path));
			writer.WriteDictionary (new Dictionary<string, VariantValue> { ["handle_token"] = VariantValue.String (handle), ["token"] = VariantValue.UInt32 (token) });
			return writer.CreateMessage ();
		}

		MessageBuffer CreateCloseCall (string path)
		{
			using var writer = connection.GetMessageWriter ();

			writer.WriteMethodCallHeader (Service, path, RequestInterface, "Close");
			return writer.CreateMessage ();
		}

		/// <summary>
		/// Calls the portal and waits until the user has finished with its dialog.
		/// </summary>
		/// <param name="create">Creates the message with the name for the request.</param>
		/// <param name="cancellationToken">Closes the dialog.</param>
		/// <returns>A task yielding the code and the values of the response.</returns>
		async Task<(uint Response, Dictionary<string, VariantValue> Results)> CallAsync (Func<string, MessageBuffer> create, CancellationToken cancellationToken)
		{
			var handle = "doodlemail" + Guid.NewGuid ().ToString ("N");
			var path = $"{DesktopPath}/request/{connection.UniqueName!.TrimStart (':').Replace ('.', '_')}/{handle}";
			var completion = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)> (TaskCreationOptions.RunContinuationsAsynchronously);

			// The response can arrive before the call returns, so the subscription comes first.
			using var subscription = await connection.WatchSignalAsync (Service, path, RequestInterface, "Response", ReadResponse, notification => {
				if (notification.HasValue)
					completion.TrySetResult (notification.Value);
				else
					completion.TrySetException (notification.Exception ?? new IOException ("The connection to the desktop ended."));
			}, ObserverFlags.EmitAll & ~ObserverFlags.EmitOnObserverDispose, false, null);

			await connection.CallMethodAsync (create (handle));

			try {
				return await completion.Task.WaitAsync (cancellationToken);
			} catch (OperationCanceledException) {
				// Wait for the portal, because the caller can end the connection next.
				await connection.CallMethodAsync (CreateCloseCall (path));
				throw;
			}
		}

		static (uint, Dictionary<string, VariantValue>) ReadResponse (Message message, object? state)
		{
			var reader = message.GetBodyReader ();

			return (reader.ReadUInt32 (), reader.ReadDictionaryOfStringToVariantValue ());
		}

		/// <summary>
		/// Closes the connection to the desktop.
		/// </summary>
		public override void Dispose ()
		{
			connection.Dispose ();
		}
	}
}
