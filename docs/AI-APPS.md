# AI apps

Let Claude, Codex, Cursor and other AI apps on your PC download files with PDM. You can then say to
your AI: "Download this with PDM and check it against this checksum."

The feature is off until you switch it on.

## Set it up

1. At the top of the PDM window, choose **AI apps**, then **Switch on**. PDM downloads a small helper (about 4 MB).
2. Choose **Connect** next to your app and restart that app.

PDM can connect Claude Desktop, Claude Code, Codex, Cursor, VS Code and the command line. For any other app that
supports MCP, type its name, choose **Get settings** and paste the result into the app.

Only AI apps on your PC can use PDM. AI websites such as chatgpt.com and claude.ai, and the Microsoft Copilot app,
cannot use it yet. If you ask them, they may make up steps that do not work.

## Choose where files go

Name the folder when you ask, on any drive: "Download this with PDM and save it in D:\Models." PDM shows the folder in
its question, and you can change it there. Without a folder, the file goes to your PDM download folder.

To let an app save somewhere without a question, choose **Allow a folder without asking** below that app in
the **AI apps** window. That covers the folder and everything below it, and you can pick a whole drive. Choose the cross next
to a folder to be asked again.

## What an AI app can do

| It can | It cannot |
|---|---|
| Check a link's file name, size and type | Open or run a file |
| Ask PDM to download a file, with a checksum and a folder | Approve its own request |
| Follow, pause, resume and cancel **its own** downloads | See your other downloads, or delete finished files |
| | See full links, browser sign-ins or your licence, or change settings |

## When PDM asks you

PDM asks in its own window before a download starts, except for folders you allowed. **Don't ask again** in that window
allows the folder shown.
PDM still asks:

- for programs and scripts
- for hidden folders such as `.git`
- after an app has started 100 GB in a day without asking

PDM refuses links that lead to your PC or home network, and system folders. If the app gives a checksum and the
file does not match, the file is not saved. After three refusals in a row, PDM stops asking for that app for ten minutes.

PDM does not use your browser sign-ins for AI apps. For a file that needs one, the AI gives you the link and you
download it yourself.

## Command line

Connect **Command line** in the same window, then open a new terminal:

```
perfectdm add https://example.com/file.zip --sha256 <hex> --wait
perfectdm list
```

`perfectdm help` shows everything. With `--wait` the exit code is 0 only when the file was saved.

## Privacy

What an AI app sees may go to the company behind it. PDM shows it as little as possible: see the
[privacy policy](../PRIVACY.md#ai-apps-optional).

## For developers

```
AI app  ──MCP──▶  perfectdm.exe (src/PDM.Agent)  ──named pipe──▶  PDM (src/PDM.App.Core/AiApps)
```

- **The rules are in PDM, never in the helper.** `AiRequestHandler` decides, `AiAppRules` holds the lists of programs and
  folders. The helper only passes messages on (`src/PDM.AgentProtocol`).
- **Each app has its own key**, stored in that app's settings. PDM keeps only a hash of it. This separates apps from each
  other. It cannot stop malware that already runs in the user's account.
- **Network guard:** `PublicOnlyHandler` checks every address on the way, including redirects.
- **The helper is a separate, signed download**, so people who do not use AI never get it. Releasing it is described in
  [DEPLOYMENT.md](DEPLOYMENT.md#5b-ai-pack).
- Tests: `tests/PDM.App.Tests/AiApps` and `AiAppWindowTests`.
