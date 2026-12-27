// SPDX-License-Identifier: GPL-3.0-only

using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using DoodleMail.Agents;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class AgentTests
	{
		static JsonObject Call (string tool, JsonObject? arguments = null)
		{
			return new JsonObject { ["client"] = "Test client", ["tool"] = tool, ["arguments"] = arguments ?? new JsonObject () };
		}

		[Test]
		public async Task ConnectionGrantsCannotExpandToOtherAccountsOrCapabilities ()
		{
			var session = new AgentSession ();
			var accounts = new Dictionary<string, string> { ["local"] = "Local Folders", ["other"] = "Other" };
			var request = Call ("list_accounts");
			var first = await session.ExecuteAsync (request, accounts, [], AllowLocal, Unexpected, default);

			accounts.Add ("new", "New");
			var repeated = await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default);

			Assert.That (repeated.ToJsonString (), Is.EqualTo (first.ToJsonString ()));
			Assert.That (repeated["accounts"]!.AsArray (), Has.Count.EqualTo (1));
			Assert.That (repeated["accounts"]![0]!["accountId"]!.GetValue<string> (), Is.EqualTo ("local"));
			Assert.That ((await session.ExecuteAsync (Call ("list_folders"), accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);
			Assert.That ((await new AgentSession ().ExecuteAsync (request, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			request["client"] = "Different client";
			Assert.That ((await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
		}

		[Test]
		public async Task ExcerptsRequireSeparateConsentAndOneTimeGrantsAreNotReused ()
		{
			var session = new AgentSession ();
			var accounts = new Dictionary<string, string> { ["local"] = "Local Folders" };
			var request = Call ("search_messages", new JsonObject { ["query"] = "roof" });

			await session.ExecuteAsync (request, accounts, [], AllowLocal, (_, _, _, _) => Task.FromResult (new JsonObject ()), default);
			request["arguments"]!["includeExcerpts"] = true;
			Assert.That ((await session.ExecuteAsync (request, accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			await session.ExecuteAsync (Call ("list_accounts"), accounts, [], (_, _, _, _, _) =>
				Task.FromResult<AgentGrant?> (new AgentGrant (["local"], false)), Unexpected, default);
			Assert.That ((await session.ExecuteAsync (Call ("list_accounts"), accounts, [], Deny, Unexpected, default))["error"], Is.Not.Null);

			request["arguments"]!["limit"] = 21;
			Assert.That ((await session.ExecuteAsync (request, accounts, [], UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
		}

		static Task<AgentGrant?> AllowLocal (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			return Task.FromResult<AgentGrant?> (new AgentGrant (["local"], true));
		}

		static Task<AgentGrant?> Deny (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			return Task.FromResult<AgentGrant?> (null);
		}

		static Task<AgentGrant?> UnexpectedPrompt (string client, AgentRequest request, string? detail, Dictionary<string, string> accounts, CancellationToken cancellationToken)
		{
			throw new AssertionException ("Unexpected permission request.");
		}

		static Task<JsonObject> Unexpected (AgentRequest request, AgentFolder[] folders, SearchHit? hit, CancellationToken cancellationToken)
		{
			throw new AssertionException ("Unexpected mailbox access.");
		}

		[AvaloniaTest]
		public async Task ConsentRequiresAnExplicitSelectionAndClosesOnCancellation ()
		{
			var owner = new Window ();
			var dialog = new AgentConsentWindow ();
			var accounts = new Dictionary<string, string> { ["local"] = "Local Folders", ["other"] = "Other" };
			var request = AgentRequest.Parse ("list_accounts", new JsonObject ())!;
			using var stop = new CancellationTokenSource ();

			try {
				owner.Show ();
				var decision = dialog.AskAsync (owner, "Test client", request, null, accounts, default);

				Assert.That (dialog.Once.IsEnabled, Is.False);
				Assert.That (dialog.Connection.IsEnabled, Is.False);
				((CheckBox) dialog.Accounts.Children[0]).IsChecked = true;
				dialog.Connection.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				var grant = await decision;

				Assert.That (grant!.Accounts, Is.EquivalentTo (new[] { "local" }));
				Assert.That (grant.Remember, Is.True);

				decision = new AgentConsentWindow ().AskAsync (owner, "Test client", request, null, accounts, stop.Token);
				stop.Cancel ();
				Assert.That (await decision, Is.Null);
			} finally {
				owner.Close ();
			}
		}

		[Test]
		public async Task CachedSearchAndReadsPreserveUnreadAndExcludeAttachments ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				using var message = new MimeMessage { Subject = "Roof repair", MessageId = "roof@example.org" };
				using var reply = new MimeMessage { Subject = "Re: Roof repair", InReplyTo = message.MessageId, Body = new TextPart ("plain") { Text = "Reply text" } };
				var session = new AgentSession ();
				var accounts = new Dictionary<string, string> { ["local"] = "Archive" };
				var folders = new[] { new AgentFolder (new Location (Destination.Inbox), "inbox", "Inbox") };
				string? opened = null;

				store.Connect ("localhost");
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var mailbox = new AgentMailbox (session, store, _ => new LocalFolderSource (inbox), (_, query) => query, (_, text) => opened = text);

				message.Body = new Multipart ("mixed") {
					new TextPart ("plain") { Text = "Visible body" },
					new TextPart ("plain") { Text = "Attachment secret", ContentDisposition = new ContentDisposition ("attachment") }
				};
				var uid = inbox.Append (message, MessageFlags.None)!.Value;
				var search = Call ("search_messages", new JsonObject { ["query"] = "subject:roof" });
				var results = await session.ExecuteAsync (search, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (results.ToJsonString (), Does.Not.Contain ("Visible body"));
				var id = results["messages"]![0]!["messageId"]!.GetValue<string> ();
				var read = Call ("get_message", new JsonObject { ["messageId"] = id });
				var open = Call ("open_message", new JsonObject { ["messageId"] = id });
				var conversation = Call ("get_conversation", new JsonObject { ["messageId"] = id });

				Assert.That ((await new AgentSession ().ExecuteAsync (read, accounts, folders, UnexpectedPrompt, Unexpected, default))["error"], Is.Not.Null);
				var body = await session.ExecuteAsync (read, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (body.ToJsonString (), Does.Contain ("Visible body").And.Not.Contain ("Attachment secret"));
				var response = await session.ExecuteAsync (open, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (response.ToJsonString (), Is.EqualTo ("""{"opened":true}"""));
				Assert.That (opened, Does.Contain ("Visible body"));
				reply.References.Add (message.MessageId);
				inbox.Append (reply, MessageFlags.None);
				var thread = await session.ExecuteAsync (conversation, accounts, folders, AllowLocal, mailbox.ExecuteAsync, default);

				Assert.That (thread["messages"]!.AsArray (), Has.Count.EqualTo (2));
				Assert.That (thread.ToJsonString (), Does.Contain ("Reply text").And.Contain ("Visible body"));
				Assert.That (inbox.ReadRows ([uid.Id]).Single ().Unread, Is.True);
				inbox.Delete (uid.Id);
				Assert.That ((await session.ExecuteAsync (read, accounts, folders, UnexpectedPrompt, mailbox.ExecuteAsync, default))["error"], Is.Not.Null);
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public async Task OnlyAnApprovedSingleMessageReadDownloadsAnUncachedBody ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var target = new Location (Destination.Account, account);
			var folder = new AgentFolder (target, "inbox", "Inbox");
			var accounts = new Dictionary<string, string> { [folder.AccountId] = "Test" };
			var session = new AgentSession ();
			var root = Directory.CreateTempSubdirectory ();
			var directory = ImapInbox.DirectoryFor (account);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			Assert.That (Directory.Exists (directory), Is.False);
			listener.Start ();
			var peer = ServeMessageAsync (listener, wire, stop.Token);

			try {
				using var store = new LocalStore (root.FullName);
				using var client = new ImapClient ();
				using var lease = SemanticIndexer.OpenCache (directory, account.Id, stop.Token);
				var cache = lease.Account;

				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				var inbox = cache.GetFolders ().Single (item => item.FullName == "INBOX");
				var page = await cache.RefreshFirstPageAsync (client, inbox.Key, [OrderBy.Index], 1, stop.Token);
				var key = page.Single ().Key;
				var row = ImapInbox.CachedHits (account, target.Folder, [key], stop.Token, null).Single ();
				var id = session.Remember (new SearchHit (target, folder.Path, row, null));
				var request = Call ("get_message", new JsonObject { ["messageId"] = id });
				int downloads = 0;
				var mailbox = new AgentMailbox (session, store, _ => throw new AssertionException ("Unexpected folder query."), (_, query) => query,
					(_, _) => throw new AssertionException ("Unexpected preview.")) {
					DownloadMessageAsync = (location, membership, cancellationToken) => {
						Assert.That (location, Is.EqualTo (target));
						Assert.That (membership, Is.EqualTo (key));
						downloads++;
						return ImapInbox.DownloadAsync (account, client, location.Folder, membership, cancellationToken, null);
					}
				};

				var denied = await session.ExecuteAsync (request, accounts, [folder], Deny, mailbox.ExecuteAsync, stop.Token);

				Assert.That (denied["error"], Is.Not.Null);
				Assert.That (downloads, Is.Zero);

				var first = await session.ExecuteAsync (request, accounts, [folder], (_, _, _, _, _) =>
					Task.FromResult<AgentGrant?> (new AgentGrant ([folder.AccountId], true)), mailbox.ExecuteAsync, stop.Token);
				var repeated = await session.ExecuteAsync (request, accounts, [folder], UnexpectedPrompt, mailbox.ExecuteAsync, stop.Token);

				Assert.That (first["cachedOnly"]!.GetValue<bool> (), Is.False);
				Assert.That (first.ToJsonString (), Does.Contain ("Birthday sale").And.Not.Contain ("private attachment"));
				Assert.That (repeated["cachedOnly"]!.GetValue<bool> (), Is.True);
				Assert.That (repeated.ToJsonString (), Does.Contain ("Birthday sale"));
				Assert.That (downloads, Is.EqualTo (1));
				Assert.That (wire.Where (line => line.Contains ("BODY.PEEK[]")), Is.EqualTo (new[] { "UID FETCH 1 (BODY.PEEK[])" }));
				Assert.That (cache.GetCachedMembership (key)!.IsSeen, Is.False);
			} finally {
				await peer;
				root.Delete (true);
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		static async Task ServeMessageAsync (TcpListener listener, List<string> wire, CancellationToken cancellationToken)
		{
			const string body = "Content-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n\r\nBirthday sale\r\n" +
				"--m\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nprivate attachment\r\n--m--\r\n";
			using var socket = await listener.AcceptTcpClientAsync (cancellationToken);
			using var stream = socket.GetStream ();
			using var reader = new StreamReader (stream, Encoding.ASCII);
			using var writer = new StreamWriter (stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

			await writer.WriteLineAsync ("* PREAUTH [CAPABILITY IMAP4rev1 NAMESPACE] ready");

			while (await reader.ReadLineAsync (cancellationToken) is { } line) {
				var parts = line.Split (' ', 2);
				var command = parts[1];

				wire.Add (command);
				if (command == "NAMESPACE")
					await writer.WriteLineAsync ("* NAMESPACE ((\"\" \"/\")) NIL NIL");
				else if (command.StartsWith ("LIST "))
					await writer.WriteLineAsync ("* LIST (\\HasNoChildren) \"/\" INBOX");
				else if (command.StartsWith ("LSUB "))
					await writer.WriteLineAsync ("* LSUB () \"/\" INBOX");
				else if (command.StartsWith ("EXAMINE ")) {
					await writer.WriteLineAsync ("* 1 EXISTS\r\n* FLAGS (\\Seen)\r\n* OK [UIDVALIDITY 17] valid\r\n* OK [UIDNEXT 2] next");
					await writer.WriteLineAsync ($"{parts[0]} OK [READ-ONLY] selected");
					continue;
				} else if (command == "UID FETCH 1 (BODY.PEEK[])")
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 BODY[] {{{body.Length}}}\r\n{body})");
				else if (command.StartsWith ("FETCH ") || command.StartsWith ("UID FETCH "))
					await writer.WriteLineAsync ($"* 1 FETCH (UID 1 FLAGS () RFC822.SIZE {body.Length} ENVELOPE (NIL \"Offer\" NIL NIL NIL NIL NIL NIL NIL NIL))");
				else
					throw new AssertionException ("Unexpected IMAP command: " + command);

				await writer.WriteLineAsync ($"{parts[0]} OK done");
			}
		}

		[Test]
		public async Task PipeRejectsMalformedFramesAndKeepsGrantsOnOneConnectionOnly ()
		{
			var name = "DoodleMail.test." + Guid.NewGuid ().ToString ("N");
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			var token = timeout.Token;
			var accounts = new Dictionary<string, string> { ["local"] = "Local Folders" };
			int prompts = 0;
			var server = new AgentServer (name, (session, request, stop) => session.ExecuteAsync (request, accounts, [],
				(client, action, detail, choices, cancellation) => {
					prompts++;
					return AllowLocal (client, action, detail, choices, cancellation);
				}, Unexpected, stop));

			try {
				using var invalid = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await invalid.ConnectAsync (token);
				await invalid.WriteAsync (BitConverter.GetBytes (AgentPipe.RequestLimit + 1), token);
				Assert.That (await invalid.ReadAsync (new byte[1], token), Is.Zero);

				for (int i = 1; i <= 2; i++) {
					using var client = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

					await client.ConnectAsync (token);
					for (int call = 0; call < 2; call++) {
						await AgentPipe.WriteAsync (client, Call ("list_accounts"), AgentPipe.RequestLimit, token);
						var response = await AgentPipe.ReadAsync (client, AgentPipe.ResponseLimit, token);

						Assert.That (response["accounts"]![0]!["name"]!.GetValue<string> (), Is.EqualTo ("Local Folders"));
						Assert.That (prompts, Is.EqualTo (i));
					}
				}
			} finally {
				await server.StopAsync ();
			}
		}

		[Test]
		public async Task DisconnectAndRevocationCancelPendingOperations ()
		{
			var name = "DoodleMail.test." + Guid.NewGuid ().ToString ("N");
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (10));
			var token = timeout.Token;
			var pending = new TaskCompletionSource<CancellationToken> (TaskCreationOptions.RunContinuationsAsynchronously);
			Task? stopping = null;
			var server = new AgentServer (name, async (_, _, stop) => {
				pending.SetResult (stop);
				await Task.Delay (Timeout.Infinite, stop);
				return new JsonObject ();
			});

			try {
				using var first = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await first.ConnectAsync (token);
				await AgentPipe.WriteAsync (first, Call ("list_accounts"), AgentPipe.RequestLimit, token);
				var request = await pending.Task.WaitAsync (token);

				first.Dispose ();
				await Assert.ThatAsync (async () => await Task.Delay (Timeout.Infinite, request).WaitAsync (token), Throws.InstanceOf<OperationCanceledException> ());
				Assert.That (request.IsCancellationRequested, Is.True);
				pending = new TaskCompletionSource<CancellationToken> (TaskCreationOptions.RunContinuationsAsynchronously);
				using var second = new NamedPipeClientStream (".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

				await second.ConnectAsync (token);
				await AgentPipe.WriteAsync (second, Call ("list_folders"), AgentPipe.RequestLimit, token);
				request = await pending.Task.WaitAsync (token);
				stopping = server.StopAsync ();
				await stopping.WaitAsync (token);
				Assert.That (request.IsCancellationRequested, Is.True);
			} finally {
				await (stopping ?? server.StopAsync ());
			}
		}
	}
}
