// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoodleMail.Agents;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Accepts local connections on the desktop dispatcher and serializes consent and mailbox work.
	/// </summary>
	internal sealed class AgentServer
	{
		const int Capacity = 4;

		readonly Func<AgentSession, JsonObject, CancellationToken, Task<JsonObject>> handle;
		readonly CancellationTokenSource stop = new CancellationTokenSource ();
		readonly SemaphoreSlim gate = new SemaphoreSlim (1, 1);
		readonly Task workers;

		/// <summary>
		/// Opens the current user's endpoint. Each client has an independent set of grants and result handles.
		/// </summary>
		internal AgentServer (string name, Func<AgentSession, JsonObject, CancellationToken, Task<JsonObject>> handle)
		{
			var listeners = new List<NamedPipeServerStream> ();

			this.handle = handle;

			try {
				for (int i = 0; i < Capacity; i++)
					listeners.Add (Listen (name));
			} catch {
				foreach (var listener in listeners)
					listener.Dispose ();

				throw;
			}

			workers = Task.WhenAll (listeners.Select (RunAsync));
		}

		static NamedPipeServerStream Listen (string name)
		{
			if (!OperatingSystem.IsWindows ())
				return new NamedPipeServerStream (name, PipeDirection.InOut, Capacity, PipeTransmissionMode.Byte,
					PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

			using var identity = WindowsIdentity.GetCurrent ();
			var security = new PipeSecurity ();
			var network = new SecurityIdentifier (WellKnownSidType.NetworkSid, null);

			security.SetOwner (identity.User!);
			security.AddAccessRule (new PipeAccessRule (network, PipeAccessRights.FullControl, AccessControlType.Deny));
			security.AddAccessRule (new PipeAccessRule (identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));

			return NamedPipeServerStreamAcl.Create (name, PipeDirection.InOut, Capacity, PipeTransmissionMode.Byte,
				PipeOptions.Asynchronous, 0, 0, security);
		}

		/// <summary>
		/// Revokes all grants, cancels pending prompts and waits for cache users to finish before shutdown.
		/// </summary>
		internal async Task StopAsync ()
		{
			stop.Cancel ();
			await workers;
			stop.Dispose ();
			gate.Dispose ();
		}

		async Task RunAsync (NamedPipeServerStream pipe)
		{
			using (pipe) {
				while (!stop.IsCancellationRequested) {
					try {
						await pipe.WaitForConnectionAsync (stop.Token);

						try {
							await ServeAsync (pipe);
						} finally {
							pipe.Disconnect ();
						}
					} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
						return;
					} catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) {
						if (ex is not EndOfStreamException)
							Trace.TraceWarning ("Agent connection closed ({0}).", ex.GetType ().Name);
					}
				}
			}
		}

		async Task ServeAsync (NamedPipeServerStream pipe)
		{
			var session = new AgentSession ();
			using var connection = CancellationTokenSource.CreateLinkedTokenSource (stop.Token);
			var token = connection.Token;
			var next = AgentPipe.ReadAsync (pipe, AgentPipe.RequestLimit, token);

			try {
				while (!token.IsCancellationRequested) {
					var request = await next;

					// EOF or a pipelined frame invalidates a pending consent prompt.
					next = AgentPipe.ReadAsync (pipe, AgentPipe.RequestLimit, token);
					var work = DispatchAsync (session, request, token);

					if (await Task.WhenAny (work, next) == next)
						connection.Cancel ();

					var response = await work;

					token.ThrowIfCancellationRequested ();

					await AgentPipe.WriteAsync (pipe, response, AgentPipe.ResponseLimit, token);
				}
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				return;
			} finally {
				connection.Cancel ();
				await ((Task) next).ConfigureAwait (ConfigureAwaitOptions.SuppressThrowing);
			}
		}

		async Task<JsonObject> DispatchAsync (AgentSession session, JsonObject request, CancellationToken cancellationToken)
		{
			await gate.WaitAsync (cancellationToken);

			try {
				cancellationToken.ThrowIfCancellationRequested ();

				return await handle (session, request, cancellationToken);
			} catch (Exception ex) when (ex is not OperationCanceledException && (MainWindow.IsConnectionError (ex) ||
				ex is ArgumentException or JsonException or MailKit.FolderNotFoundException || SemanticModel.IsRuntimeError (ex))) {
				Trace.TraceWarning ("Agent request failed ({0}).", ex.GetType ().Name);
				return AgentSession.Error ("Cannot complete this request with cached mail. Check the search syntax or refresh the folders in Doodle Mail.");
			} finally {
				gate.Release ();
			}
		}
	}
}
