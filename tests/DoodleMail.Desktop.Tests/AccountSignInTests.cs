// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using DoodleMail.Storage;
using MailKit.Security;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class AccountSignInTests
	{
		/// <summary>
		/// Interrupting an incoming connection during TLS cancels the operation, while
		/// a peer dropping the same handshake still reports a connection failure.
		/// </summary>
		[TestCase (true)]
		[TestCase (false)]
		public async Task IncomingHandshakeDistinguishesCancellationFromDisconnect (bool cancel)
		{
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));

			listener.Start ();
			var endpoint = (IPEndPoint) listener.LocalEndpoint;
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", endpoint.Address.ToString (), endpoint.Port) {
				Security = ConnectionSecurity.SslTls
			};
			var connection = AccountSignIn.VerifyIncomingAsync (account, "", stop.Token);
			using var peer = await listener.AcceptTcpClientAsync (stop.Token);

			// Wait for the client to start TLS, rather than canceling the TCP connection.
			await peer.GetStream ().ReadExactlyAsync (new byte[1], stop.Token);
			if (cancel) {
				stop.Cancel ();
				var error = Assert.CatchAsync<OperationCanceledException> (() => connection.WaitAsync (TimeSpan.FromSeconds (5)));

				Assert.That (error!.CancellationToken, Is.EqualTo (stop.Token));
			} else {
				peer.Close ();
				Assert.ThrowsAsync<SslHandshakeException> (() => connection.WaitAsync (TimeSpan.FromSeconds (5)));
			}
		}
	}
}
