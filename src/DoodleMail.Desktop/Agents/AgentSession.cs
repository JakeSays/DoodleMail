// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Actions that can be approved together for a connection, separately for each account.
	/// </summary>
	[Flags]
	internal enum AgentPermissions
	{
		None = 0,
		Search = 1,
		ReadMessages = 2,
		ReadConversations = 4,
		OpenMessages = 8,
		All = Search | ReadMessages | ReadConversations | OpenMessages
	}

	/// <summary>
	/// A validated tool call. Only the desktop decides which permission it requires.
	/// </summary>
	internal sealed record AgentRequest (string Tool, string Description, AgentPermissions Required, string? AccountId, string? FolderId, string? MessageId,
		string? Query, ScoutSearchMode Mode, bool Excerpts, int Limit)
	{
		/// <summary>
		/// Builds a cached search using the agent's fixed Gmail syntax, independent of desktop preferences.
		/// An explicit semantic: topic takes precedence over the prose mode flag.
		/// </summary>
		internal FolderQuery CreateSearchQuery ()
		{
			if (Query == null || Mode is not (ScoutSearchMode.Keyword or ScoutSearchMode.Semantic))
				throw new InvalidOperationException ("A keyword or semantic search request is required.");

			return FolderQuery.FromInput (Query, MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail, remote: false, byMeaning: Mode == ScoutSearchMode.Semantic);
		}

		/// <summary>
		/// Validates the wire arguments independently of the MCP client's schema checks.
		/// </summary>
		internal static AgentRequest? Parse (string tool, JsonObject args)
		{
			string[] allowed = tool switch {
				"list_folders" => ["accountId"],
				"search_messages" => ["accountId", "folderId", "query", "mode", "includeExcerpts", "limit"],
				"get_message" or "get_conversation" or "open_message" => ["messageId"],
				_ => []
			};

			if (args.Any (pair => !allowed.Contains (pair.Key) || pair.Value is not JsonValue))
				return null;

			var query = args["query"]?.GetValue<string> ();
			var message = args["messageId"]?.GetValue<string> ();
			var mode = ScoutSearchMode.Keyword;

			if (args["mode"] is JsonValue value) {
				if (!value.TryGetValue<string> (out var name) || ScoutSearch.ParseMode (name) is not { } parsed)
					return null;

				mode = parsed;
			}

			var excerpts = args["includeExcerpts"]?.GetValue<bool> () ?? false;
			var limit = args["limit"]?.GetValue<int> () ?? 10;
			var (description, required) = tool switch {
				"list_accounts" => ("List account names", AgentPermissions.Search),
				"list_folders" => ("List folder names", AgentPermissions.Search),
				"search_messages" when !string.IsNullOrWhiteSpace (query) && query.Length <= 512 => excerpts ?
					("Search mail and return headers and text excerpts", AgentPermissions.Search | AgentPermissions.ReadMessages) :
					("Search mail and return headers only", AgentPermissions.Search),
				"get_message" when message != null => ("Read the text of this message", AgentPermissions.ReadMessages),
				"get_conversation" when message != null => ("Read cached conversation text across folders", AgentPermissions.ReadConversations),
				"open_message" when message != null => ("Open this message on your screen without sharing its text", AgentPermissions.OpenMessages),
				_ => (null, AgentPermissions.None)
			};

			if (description == null || limit is < 1 or > 20)
				return null;

			return new AgentRequest (tool, description, required, args["accountId"]?.GetValue<string> (), args["folderId"]?.GetValue<string> (),
				message, query, mode, excerpts, limit);
		}
	}

	/// <summary>
	/// Identifies an account by its existing login and host label and optional user-chosen name.
	/// </summary>
	internal sealed record AgentAccount (string Name, string? DisplayName = null)
	{
		/// <summary>
		/// Uses the local account description, not the sender name used in outgoing mail.
		/// </summary>
		internal AgentAccount (MailAccount account) : this (account.Label, string.IsNullOrWhiteSpace (account.Description) ? null : account.Description.Trim ())
		{
		}

		/// <summary>
		/// Gets the label shown before sharing the account names with an assistant.
		/// </summary>
		internal string ConsentLabel => DisplayName == null || DisplayName == Name ? Name : $"{DisplayName} - {Name}";
	}

	/// <summary>
	/// Identifies a folder from the current desktop tree, never a path supplied by a client.
	/// </summary>
	internal sealed record AgentFolder (Location Target, string Id, string Path)
	{
		/// <summary>
		/// Gets the account scope. POP downloads and other archived mail share one local store.
		/// </summary>
		internal string AccountId => Target.Account?.Id.ToString ("N") ?? "local";
	}

	/// <summary>
	/// The accounts and permissions approved for this call or the rest of this connection.
	/// </summary>
	internal sealed record AgentGrant (HashSet<string> Accounts, AgentPermissions Permissions, bool Remember);

	/// <summary>
	/// Owns grants and opaque result handles for exactly one connected bridge.
	/// </summary>
	internal sealed class AgentSession
	{
		readonly Dictionary<string, AgentPermissions> permissions = [];
		readonly Dictionary<string, SearchHit> messages = [];
		readonly Queue<string> order = [];
		string? client;

		/// <summary>
		/// Creates a tool error without returning exception details, paths or mail to the caller.
		/// </summary>
		internal static JsonObject Error (string message) => new JsonObject { ["error"] = message };

		/// <summary>
		/// Retains a bounded set of search and conversation results, not raw message bodies.
		/// </summary>
		internal string Remember (SearchHit hit)
		{
			var key = hit.Key.ToString ("N");

			if (messages.TryAdd (key, hit)) {
				order.Enqueue (key);

				if (order.Count > 256)
					messages.Remove (order.Dequeue ());
			}

			return key;
		}

		/// <summary>
		/// Resolves handles and obtains consent before passing a restricted set of folders to the mailbox.
		/// </summary>
		/// <remarks>
		/// An unqualified request reuses only accounts with every required permission. New accounts never join
		/// an existing grant. A specific account outside that subset requires a new decision.
		/// </remarks>
		internal async Task<JsonObject> ExecuteAsync (JsonObject frame, Dictionary<string, AgentAccount> accounts, AgentFolder[] folders,
			Func<string, AgentRequest, string?, Dictionary<string, string>, CancellationToken, Task<AgentGrant?>> prompt,
			Func<AgentRequest, AgentFolder[], SearchHit?, CancellationToken, Task<JsonObject>> execute, CancellationToken cancellationToken)
		{
			if (frame["client"]?.GetValue<string> () is not { Length: > 0 and <= 128 } name ||
				(client != null && client != name) || frame["tool"]?.GetValue<string> () is not string tool ||
				frame["arguments"] is not JsonObject args || AgentRequest.Parse (tool, args) is not { } request)
				return Error ("Invalid Doodle Mail request.");

			client = name;
			SearchHit? hit = null;
			var scope = request.AccountId;
			var detail = request.Query;

			if (request.MessageId != null) {
				if (!messages.TryGetValue (request.MessageId, out hit) || !folders.Any (folder => folder.Target == hit.Folder))
					return Error ("Result expired. Search again on this connection.");

				scope = hit.Folder.Account?.Id.ToString ("N") ?? "local";
				detail = hit.Subject;
			}

			if (request.FolderId != null) {
				folders = folders.Where (folder => folder.Id == request.FolderId && (scope == null || scope == folder.AccountId)).ToArray ();

				if (folders.Length != 1)
					return Error ("Folder unavailable. List folders again.");

				scope = folders[0].AccountId;
				detail = $"{folders[0].Path}: {detail}";
			}

			if (scope != null)
				accounts = accounts.Where (pair => pair.Key == scope).ToDictionary ();

			if (accounts.Count == 0)
				return Error ("Account unavailable.");

			var allowed = accounts.Keys.Where (id => permissions.GetValueOrDefault (id).HasFlag (request.Required)).ToHashSet ();

			if (allowed.Count == 0) {
				var choices = accounts.ToDictionary (pair => pair.Key, pair => pair.Value.ConsentLabel);
				var grant = await prompt (name, request, detail, choices, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (grant == null || grant.Accounts.Count == 0 || !grant.Accounts.IsSubsetOf (accounts.Keys) ||
					!grant.Permissions.HasFlag (request.Required) || (grant.Permissions & ~AgentPermissions.All) != 0)
					return Error ("Access denied by Doodle Mail.");

				allowed = grant.Accounts;

				if (grant.Remember) {
					foreach (var id in allowed)
						permissions[id] = permissions.GetValueOrDefault (id) | grant.Permissions;
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (tool == "list_accounts") {
				var list = new JsonArray ();

				foreach (var (id, account) in accounts.Where (pair => allowed.Contains (pair.Key))) {
					var item = new JsonObject { ["accountId"] = id, ["name"] = account.Name };

					if (account.DisplayName != null)
						item["displayName"] = account.DisplayName;

					list.Add ((JsonNode) item);
				}

				return new JsonObject { ["accounts"] = list };
			}

			folders = folders.Where (folder => accounts.ContainsKey (folder.AccountId) && allowed.Contains (folder.AccountId)).ToArray ();

			if (tool == "list_folders") {
				var list = new JsonArray ();

				foreach (var folder in folders)
					list.Add ((JsonNode) new JsonObject { ["accountId"] = folder.AccountId, ["folderId"] = folder.Id, ["path"] = folder.Path });

				return new JsonObject { ["folders"] = list };
			}

			return await execute (request, folders, hit, cancellationToken);
		}
	}
}
