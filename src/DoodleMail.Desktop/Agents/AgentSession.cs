// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Nodes;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// A validated tool call. Only the desktop decides which permission it requires.
	/// </summary>
	internal sealed record AgentRequest (string Tool, string Permission, string? AccountId, string? FolderId, string? MessageId,
		string? Query, bool Semantic, bool Excerpts, int Limit)
	{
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
			var mode = args["mode"]?.GetValue<string> () ?? "keyword";
			var excerpts = args["includeExcerpts"]?.GetValue<bool> () ?? false;
			var limit = args["limit"]?.GetValue<int> () ?? 10;
			var permission = tool switch {
				"list_accounts" => "List account names",
				"list_folders" => "List folder names",
				"search_messages" when !string.IsNullOrWhiteSpace (query) && query.Length <= 512 =>
					excerpts ? "Search mail and return headers and text excerpts" : "Search mail and return headers only",
				"get_message" when message != null => "Read individual messages. Doodle Mail downloads missing messages from your mail server and shares only the text.",
				"get_conversation" when message != null => "Read cached conversation text across folders",
				"open_message" when message != null => "Open messages on your screen without sharing their text",
				_ => null
			};

			if (permission == null || limit is < 1 or > 20 || mode is not ("keyword" or "semantic"))
				return null;

			return new AgentRequest (tool, permission, args["accountId"]?.GetValue<string> (), args["folderId"]?.GetValue<string> (),
				message, query, mode == "semantic", excerpts, limit);
		}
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
	/// The account selection and lifetime approved in Doodle Mail for a single capability.
	/// </summary>
	internal sealed record AgentGrant (HashSet<string> Accounts, bool Remember);

	/// <summary>
	/// Owns grants and opaque result handles for exactly one connected bridge.
	/// </summary>
	internal sealed class AgentSession
	{
		readonly Dictionary<(string Tool, bool Excerpts), HashSet<string>> permissions = [];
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
		/// An unqualified request reuses only the approved subset. New accounts never join an existing grant.
		/// A specific account outside that subset requires a new decision.
		/// </remarks>
		internal async Task<JsonObject> ExecuteAsync (JsonObject frame, Dictionary<string, string> accounts, AgentFolder[] folders,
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

			var capability = (request.Tool, request.Excerpts);
			var allowed = permissions.GetValueOrDefault (capability);

			if (allowed == null || !allowed.Overlaps (accounts.Keys)) {
				var grant = await prompt (name, request, detail, accounts, cancellationToken);

				cancellationToken.ThrowIfCancellationRequested ();

				if (grant == null || grant.Accounts.Count == 0 || !grant.Accounts.IsSubsetOf (accounts.Keys))
					return Error ("Access denied by Doodle Mail.");

				if (grant.Remember) {
					allowed ??= [];
					allowed.UnionWith (grant.Accounts);
					permissions[capability] = allowed;
				} else {
					allowed = grant.Accounts;
				}
			}

			cancellationToken.ThrowIfCancellationRequested ();

			if (tool == "list_accounts") {
				var list = new JsonArray ();

				foreach (var (id, label) in accounts.Where (pair => allowed.Contains (pair.Key)))
					list.Add ((JsonNode) new JsonObject { ["accountId"] = id, ["name"] = label });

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
