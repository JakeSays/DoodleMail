# Set up Scout

Choose [GitHub Copilot](#github-copilot), [ChatGPT](#chatgpt), [Claude](#claude)
or a local server. Scout starts
off and never switches providers automatically. You can chat with the
selected model or [ask about an email, a conversation or your cached mail](#choose-a-context).
Ordinary [mail search](search.md) doesn't contact the chat provider.

## GitHub Copilot

If GitHub Copilot isn't listed, your build may [omit the provider](../README.md#optional-scout-providers).

1. Use a GitHub account with Copilot access. Scout uses an existing sign-in
   available to the bundled Copilot runtime. If needed, sign in outside
   Doodle Mail with `copilot login` or `gh auth login`.
2. Open **Settings → AI → Scout**, select **GitHub Copilot** and read the
   privacy notice. **Connect** checks the account and lists models without
   sending a chat prompt or any mail.
3. Check the displayed account and choose a model. If `auto` is listed,
   selecting it lets Copilot choose the model. **Test connection** is
   optional; it asks for “OK” without sending any mail.
4. Choose **Save** and [start a chat](#chat-with-scout). Scout saves the
   account name, host and model, not your GitHub credentials. If the account
   changes or the model becomes unavailable, reconnect or choose **List
   models** instead of resending. **Disconnect** and **Save** turn Scout
   off without signing you out of GitHub.

**Privacy and usage:** Tests and chats use your Copilot subscription.
Copilot receives your questions, chat history and any mail context you
choose. **My mail** sends the question before searching, even if nothing
matches. Copilot can request up to two searches of the selected scope,
see up to ten subjects and read up to five verified excerpts with dates.
Only use it for information you can share with the service. Scout doesn't
give Copilot access to your files, shell or configured MCP servers.

## ChatGPT

1. In **Settings → AI → Scout**, select **ChatGPT** and read the privacy
   notice. You may need an eligible paid ChatGPT subscription to test
   the connection or chat with Scout.
2. Choose **Continue with ChatGPT**. In your browser, select the account
   and workspace and allow Doodle Mail to use your ChatGPT plan. Sign-in
   alone doesn't authorize inference. If you declined plan access, use
   **Continue with ChatGPT** again to grant it.
3. Choose a model and **Save**. To switch registrations, choose a saved
   account and **List models**, or choose **Add account** and sign in.
   The numbers distinguish registrations with the same email address.
   Signing in and listing models send no mail and don't run a prompt.
4. **Test connection** and chats use your eligible plan or available credits.
   Use [Manage usage](https://chatgpt.com/settings/usage) to check plan and
   app limits. Scout never switches to API billing or another provider.

**Privacy:** OpenAI receives your prompts, chat history and selected mail
context. **My mail** sends the question even if no matches are found.
ChatGPT can request two searches in the selected folders, see up to ten
subjects and read up to five verified excerpts with dates. Only use it
for information you can share with OpenAI. Scout requests `store: false`
and resends the needed history. It doesn't import your ChatGPT conversations.

**Sign out now** takes effect immediately, even if you discard preference
edits. Scout attempts to revoke the renewable session, clears its local
tokens and keeps the registration for later sign-in. If revocation isn't
confirmed, disconnect the app in ChatGPT settings. Selecting **None** and
saving only disables Scout; it doesn't sign you out. Registrations and
tokens are protected in `scout-chatgpt.dat` beside `settings.json`, using
the same desktop credential protection as mail accounts.

## Claude

1. In [Claude Console](https://platform.claude.com/keys/api-keys), create a
   personal API key scoped to **one workspace**. Scout doesn't use your
   Claude Desktop or Claude Code sign-in. Neither app is required.
2. Open **Settings → AI → Scout**, choose **Claude** and read the privacy
   notice. Paste the key and choose **List models**. This contacts Anthropic
   without sending mail or running a prompt.
3. Choose a model and **Save**. **Test connection** is optional. Tests and
   chats use API credits or incur API charges, separate from chat limits.
   Check [Console billing](https://platform.claude.com/spending/billing)
   and any [monthly API credits](https://support.claude.com/en/articles/17154008)
   before testing. A single **My mail** question can make several API calls.

**Privacy:** Anthropic receives your prompts, chat history and any selected
mail context. **My mail** sends your question even if there are no results.
Claude can search twice in the selected scope and receive up to ten subjects
and five verified excerpts with dates. Scout doesn't expose files, shell
commands or external MCP tools to Claude.

Saving protects the key with the same desktop credential protection as
mail accounts in a separate `scout-claude-<id>.dat` file. To replace it,
enter a new key, list models again, choose a model and save. Saving another
provider or **None** removes the local key. To revoke it at Anthropic,
delete it in Claude Console.

## Local servers

Choose **one** server to run on the same computer as Doodle Mail. If you
already have a server and a chat model, skip to [Connect Scout](#connect-scout).

| Server | Good for | API base URL used by Scout |
| --- | --- | --- |
| [Ollama](#ollama) | A quick setup from a terminal | `http://127.0.0.1:11434/v1` |
| [LM Studio](#lm-studio) | Browsing, downloading and loading models in a desktop app | `http://127.0.0.1:1234/v1` |

**Privacy:** For local servers, Scout uses the OpenAI-compatible API, not an OpenAI account.
It connects only to this computer, but a local server can forward requests
to a cloud model. Choose a downloaded model for on-device processing. Scout
doesn't download models, send mail during setup or fall back to another server.

## Ollama

1. Install Ollama for your operating system:
   - **Windows:** [Download Ollama for Windows](https://ollama.com/download/windows),
     choose **Download manually** and run `OllamaSetup.exe`. Ollama normally
     starts in the background. Open a new PowerShell window after installation.
   - **Linux:** Follow the [Ollama Linux installation instructions](https://docs.ollama.com/linux).
     If you installed the systemd service, start it with `sudo systemctl start ollama`.
2. Run `ollama list` in a terminal. If it prints a table, even an empty one,
   the server is running. If it can't connect, launch Ollama from the Windows
   Start menu or run `ollama serve` in a separate terminal. Leave that terminal
   open while you use Scout. Don't start a second server if one is already running.
3. If you don't already have a local chat model, download
   [Qwen2.5 0.5B](https://ollama.com/library/qwen2.5:0.5b). It's about 398 MB
   in addition to Ollama itself and is enough for a connection test.

   ```sh
   ollama pull qwen2.5:0.5b
   ollama list
   ```

4. Check that `qwen2.5:0.5b` appears in the **NAME** column, then
   [connect Scout](#connect-scout). You don't need to start an interactive
   `ollama run` session.

## LM Studio

1. [Download the LM Studio desktop app](https://lmstudio.ai/download) for
   your operating system. On **Windows**, run the installer. On **Linux**,
   mark the downloaded AppImage as executable in your file manager's
   permissions and open it.
2. Open **Discover** (`Ctrl+2`). Search for
   [`Qwen/Qwen2.5-0.5B-Instruct-GGUF`](https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF)
   and download the `Q4_K_M` variant, or use a chat model you already have.
   You only need one variant.
3. Open **Chat**, open the model picker at the top and select the downloaded
   model to load it. Wait for it to finish loading.
4. Open **Developer**. In [Server Settings](https://lmstudio.ai/docs/developer/core/server/settings),
   check that **Server Port** is `1234` and **Serve on Local Network** is off.
   Scout doesn't send API tokens, so use a loopback-only server that doesn't
   require authentication.
5. Turn on **Start server**. Leave the server running while you use Scout.
   If you've already configured the [LM Studio server](https://lmstudio.ai/docs/developer/core/server),
   you can also start it with `lms server start`.

## Connect Scout

1. Click the dog portrait on Doodle Mail's toolbar and choose **Set up Scout**,
   or open **Settings → AI → Scout**.
2. Under **AI provider**, choose **Ollama** or **LM Studio**. If you changed
   the port, choose **Custom (OpenAI-compatible)** and enter the API base URL,
   for example `http://localhost:8080/v1`. Include `/v1`, not `/v1/models`
   or `/v1/chat/completions`.
3. Choose **List models** and select a chat model, or type its exact ID.
   Use the ID your server reports, which may differ from the download name.
   Embedding models such as MiniLM can't reply to chat requests.
4. Choose **Test connection**. Scout sends only the prompt `Reply with just
   the word OK.` The first request may take longer while the server loads the
   model. Look for **Connection successful. The chat model replied.**
5. Choose **Save** and close Settings to [chat with Scout](#chat-with-scout).
   To disconnect later, select **None** and save. This doesn't stop the
   server or delete downloaded models.

## Summarize a message or conversation

Once you've saved a Scout provider and model, the action below the subject
depends on your selection. Opening mail alone never requests a summary.

- **Summarize this message...** sends the displayed message's plain text,
  including quoted replies. Select an individual reply in the expanded
  message list to summarize just that reply.
- **Summarize this conversation...** uses cached text from up to the 20
  most recent messages in the selected conversation, oldest first. Scout
  skips missing messages rather than downloading them. If text is missing
  or shortened, the summary shows how many messages contributed. Choose a
  numbered **Source** to open the corresponding message in the reader.

Scout asks for up to three bullet points, including requests and deadlines.
Points may appear while Scout is still working. **Ask Scout** becomes
available only when the summary is complete. Check the summary against the
originals before acting on it.

After a successful summary or reply suggestion, Scout can keep the GitHub
Copilot runtime running for faster results. Each request uses a separate
session, which Scout deletes before reusing the runtime.

Either action sends up to 6,000 characters of mail text in total, without
headers, attachments, images or chat history. Scout skips encrypted mail.
Normal provider usage charges or limits apply.

Select **Summary** to collapse or reopen the result without another request.
Changing the selection, provider or model clears it. **Cancel** stops
waiting but can't recall text already sent. **Ask Scout** opens a **This email**
or **This conversation** chat with the same excerpts and summary ready for
follow-up questions. Scout asks before replacing an existing chat or unsent
question.

## Draft with Scout

Choose **Reply** or **Reply all**, then select **Help me reply** in the
floating bubble. Typing in the message or pressing **Escape** dismisses
the bubble. To reopen it, press **Ctrl+/** in the body or select the Scout
button to the right of the formatting toolbar. Typing `/` by itself
inserts a slash.

Optionally describe what you want to say, such as “Politely decline and
suggest next Tuesday.” Only **Generate** requests the first preview.

Scout sends your instructions and up to 6,000 characters of the original
email's plain text to the provider shown in the bubble. This uses the
original email even if you selected only part of it to quote. Scout doesn't
include headers, attachments, your draft or chat history. The option isn't
available for encrypted messages.

**Regenerate** starts over with your current instructions. **Make shorter**
and **Change tone** also send the last completed suggestion for revision.
Closing the bubble discards the preview without changing your draft but can't recall
text already sent to the provider.

Check the suggestion, then choose **Insert** to add it above any existing
text, signature and quote. You can edit it in the composer. Scout never
sends the reply.

## Chat with Scout

Click the dog portrait and type a message. Press **Enter** or choose **Send**.
Use **Shift+Enter** for a new line. For example, try “Suggest three subject
lines for a picnic invitation,” then “Make the second one shorter.”
Drag the panel's left edge to make the chat wider or narrower.

By default, Scout sends only what you type and the previous messages and
replies in this chat to your selected provider. Anything you paste into the
box is part of your message.

**Cancel** stops waiting for a reply and restores your draft. Closing the
panel also cancels a pending reply but keeps an ordinary chat in memory.
Choose **New chat** to start over. Doodle Mail clears the chat when you
change the provider, account, API key or model or quit the app. Your provider may have its own
retention policy. To change providers, open **Settings → AI → Scout**.

## Choose a context

Choose a **Context** above the input box. Nothing is sent until you send a
question. The choices then hide to make room for the chat. Choose **New chat**
to pick a different context or search scope.

| Context | What Scout includes with each question |
| --- | --- |
| **General chat** (default) | Only your prompts and replies in this chat. |
| **This email** | The open email's body, including any signatures or quoted replies. Wait for the message to appear in the reader, then try “What do I need to do by Friday?” |
| **This conversation** | Cached text from the selected thread, including collapsed replies. Choose a thread with multiple messages, then try “What did we agree on?” |
| **My mail** | Up to five matching passages from cached mail in the selected scope, with subjects and available sent and received dates. Try “When is my flight to Boston?” |

For a conversation, Scout reads up to the 20 most recent messages from
the local cache and sends excerpts oldest first. It skips trailing and nested
quotes but keeps first-level quotes with inline replies, so you can tell
which question each answer addresses. If space is tight, Scout keeps the
answers before the quotes. It doesn't download missing messages or mark them read.
Follow-ups use the same excerpts. To include newly cached replies, start a
new chat and select **This conversation** again.

**My mail** starts with **Current folder**. Use the menu beside it to include
**Subfolders** (the folder and its descendants), **Current account** or
**All accounts**. In the Unified Inbox, choose between the combined inboxes
and all accounts. POP downloads share the local Inbox. Broader scopes skip
Junk, Trash and their subfolders unless you check **Include Junk and Trash**.
Scout never searches the Outbox.

Scout's scope is independent of the main search bar. Switching folders starts
a fresh chat unless the search still covers the same account or all accounts.
While Scout searches, the chat shows how many messages it has checked.
Open **Search details** to see the scope, folder count, filters, body keywords
and any queries sent to the local semantic model. These details stay in
Doodle Mail. Follow-ups reuse the original search rather than running a new one.

Scout normally ranks matches by relevance. Ask for the “most recent” or
“oldest” match to prioritize when the email arrived. A cloud provider can
also choose newest first, oldest first or relevance for each search.
**Search details** shows when Scout uses date order. The email's arrival
date isn't necessarily the date of the event it describes.

Scout gives more weight to words and word pairs that appear in fewer messages.
For example, “North Beach” counts more than “north” and “beach” scattered
through a message. Repeating a word or phrase in one email doesn't give it
extra weight. Scout looks for whole versions and codes like `5.2.0` or
`INV-2048-A`. It can also find a passage that matches enough of the rest
of the question, even if it says “two days” instead of “2-day”.

If you've enabled MiniLM, Scout also ranks passages by meaning. It combines
the two rankings, favoring passages that rank highly in both. It checks the
original messages and leaves out weaker matches rather than filling all five
source slots. It doesn't download missing mail.

For IMAP, Scout skips messages without a cached original because a preview
or an individual part isn't enough to verify a source. It ranks passages
using cached membership keys, arrival dates and deletion flags, then loads
the shortlisted messages' summaries to verify sources. It reuses recently
extracted passages in memory across chats in the same window. This cache
doesn't write message text to disk or replace verification of the original.
With a local provider, Scout searches first and doesn't send your question
if it can't verify any matching passages. With a cloud provider, the model can
choose hybrid, keyword, exact or semantic search and look up a reference
it found in another email. Semantic search requires MiniLM. Only the
first question in **My mail** gives the cloud provider search and read tools.

Use the numbered **Sources** below a reply to check the model's answer.
Each button selects the message in the message list and shows it in the
reader. If the message isn't in the current view, Doodle Mail opens its
folder and clears any search or filter. Normal folder sync and mark-as-read
settings apply. Following a source keeps your chat and its original scope.
The buttons come from Doodle Mail, not the model. Follow-ups use the same
passages, checked again before each request. For a different topic, choose
**New chat** and select **My mail** again.

All mail contexts have a limit of 6,000 characters of plain text per request,
not counting your questions and chat history. For a selected email or
conversation, a note above the input flags missing or shortened text.
**My mail** includes up to 160 characters of each subject, the date in the
original email's Date header and the local mailbox receipt date when known.
These dates tell you when a notification was sent or received, not necessarily
when the event happened. Scout doesn't add other headers, attachments or images.
Encrypted messages aren't available to Scout, even after you unlock them
in the reader.

**New chat** or closing Scout ends a mail chat and returns to **General chat**.
Leaving the selected email or thread also ends a chat about that selection.
Canceling a request can't recall text already sent. A local server can keep
requests or forward them to another service, so check where your model runs
before sharing mail.

## Troubleshooting

To check the server independently of Doodle Mail, open the model list in a
browser: [Ollama](http://127.0.0.1:11434/v1/models) or
[LM Studio](http://127.0.0.1:1234/v1/models). Look for your model's `id`
in the JSON `data` array. This check doesn't send a chat prompt.

| Symptom | What to check |
| --- | --- |
| Can't connect | Confirm the server is running and the port matches the selected provider. In LM Studio, opening **Chat** alone doesn't start the API server. |
| No models listed | Run `ollama list` or load the model in LM Studio, then choose **List models** again. |
| HTTP 401 or 403 | The server may require authentication. Scout doesn't support API keys. Don't put credentials in the URL. |
| HTTP 404 | Check the base URL and exact model ID. LM Studio's OpenAI-compatible API uses `/v1`, not `/api/v1`. |
| HTTP 500 after a successful chat | Scout restores your question but doesn't resend it. Try **Send** again. If it persists, check the server log at the time of the failure. |
| Test times out | Try the model in the provider's own chat first. Once it responds, retry in Scout. If it won't load, try a smaller model. |

On Windows, Ollama logs server errors in `%LOCALAPPDATA%\Ollama\server.log`.
A completion error ending in `EOF` means the connection to the model runner
closed early. If this keeps happening, wait until the model is idle, run
`ollama stop qwen2.5:0.5b` (substitute your model ID), then retry in Scout.
Ollama reloads the model on the next request.

For developers, **List models** calls `GET /v1/models`. **Test connection**
calls `POST /v1/chat/completions` with one user message and `stream: false`.
Scout expects nonempty text in `choices[0].message.content`. A successful
model listing alone doesn't verify that the model can chat.
