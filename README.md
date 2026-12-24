<div align="center">

# Axiom

**A native Windows AI workspace: run models on your own PC, on your own server, or in the cloud.**

![Release](https://img.shields.io/badge/release-V1.18.0-brightgreen)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-blue)
![.NET](https://img.shields.io/badge/.NET-10%20WPF-purple)
![License](https://img.shields.io/badge/license-PolyForm%20Noncommercial-lightgrey)

### [⬇ Download Axiom for Windows](https://github.com/YoMosa2009/Axiom-Harness/releases/latest)

Free with local models or your own key · Open source · Windows 10/11 (64-bit)

[Getting started](#getting-started) · [Changelog](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Terms](TERMS.md) · [Feedback](#feedback)

![Axiom Workplace: an agent run with its steps and file changes](docs/images/workplace.png)

</div>

---

## Why Axiom

- **Native, not a web wrapper.** C# and WPF on .NET 10, with no Electron.
- **Your model, your choice.** The same features work on a local GGUF model, your own
  OpenAI-compatible server, or the cloud.
- **Adapts to small models.** Axiom measures the model you load and scales prompts, tools and
  budgets so a 1B model still gives usable results.
- **Private by default.** Chats, keys and models stay on your PC. Anonymous diagnostics can be
  switched off in Settings (see [PRIVACY.md](PRIVACY.md)).

## Three ways to run a model

| | Runs on | You need |
|---|---|---|
| **Local** | Your GPU or CPU (llama.cpp) | A GGUF model; the first-run guide can download one that fits |
| **Hybrid Local** | Your own server | Any OpenAI-compatible endpoint |
| **Cloud** | Axiom Cloud or OpenRouter | An Axiom Cloud subscription ($9/month, with a free $1 trial for new accounts), or your own OpenRouter key |

## What's inside

### Chat

One conversation with every tool: attachments with previews, web search, a Python sandbox, a
calculator, Skills and Plugins, and Persona notes that tell the model about you. Type
`@ProjectCanvas` to see an answer as a live HTML, SVG or Markdown page beside the chat.

![Chat: a reply with a formatted table, and the composer with Skills, Plugins, effort and web search](docs/images/chat.png)

### Workplace

An agent for work that takes more than one step. It plans, uses tools, checks its own result, and
asks you one short question when something unclear would change the outcome.

- **Works in your folder:** it runs commands and edits files in a folder you pick, following its
  `AGENTS.md` or `CLAUDE.md`. Approve each change (Manual) or let it run (Auto).
- **Easy to undo:** every run lists its file changes with one-click **Undo**, and **Rewind** takes
  you back to before any of your messages, even after a restart.
- **Review:** open a run's changes, comment on any line, and the agent fixes them.
- **Build checks:** in Auto mode it runs your project's own build or type check before finishing.
- **Goals:** type `/goal` and a bigger task, and it works over several runs until it is done or
  needs you.
- **Talk while it works:** change the task or ask a question mid-run without stopping it.
- **Background browser:** it reads and clicks web pages in a hidden browser, away from your own
  browser and logins. Buttons that look like they buy, delete or submit always ask first.
- **`@ComputerUse`:** it drives your desktop with a vision model and checks that each action landed.

### Everywhere

- **Skills:** reusable procedures you attach once. Some answer in chat; others make a finished
  slide deck, print-ready PDF or charted report.
- **Effort:** pick Light to Ultra per message. Higher levels think longer and use more tool rounds.
- **Reply as context:** right-click an AI reply, or select part of it and press Ctrl+Shift+L, to
  attach it to your next message.
- **Themes and shortcuts:** switch themes in Settings › General. Ctrl+N starts a chat, Ctrl+K
  searches chats, and Ctrl+/ lists every shortcut.

<img src="docs/images/skills.png" alt="Skills panel: built-in Skills to attach, and Create custom Skill" width="360">

## Models you can pick

| Name in Axiom | What it runs | Good for |
|---|---|---|
| **DeepSeek 4.1F-1017** | DeepSeek V4.1 Flash 1017, through Axiom Cloud or your own OpenRouter key | Long context, coding, images |
| **Edios 1.5** | Google Gemma 4 26B A4B (free) | General chat, documents, images |
| **Hepha 2.5 Coder** | NVIDIA Nemotron 3.5 Super VL (free) | Coding, images |
| **Your Endpoint** | The model on your own server | Hybrid Local |

- In the app, DeepSeek 4.1F-1017 on your own OpenRouter key is marked **(your key)**.
- Your Endpoint appears under the name of the model your server runs.
- Workplace starts on Nemotron 3.5 Super VL, the same free model as Hepha 2.5 Coder. A run uses the
  one model you picked for every step, with no silent fallback.
- Axiom Cloud sends each request to the cheapest healthy provider at fp8 precision or better. Your
  3-hour and weekly usage is on the Usage page.

---

## Getting started

1. Download **`Axiom-Setup-…-win-x64.exe`** from the
   [latest release](https://github.com/YoMosa2009/Axiom-Harness/releases/latest) and run it. It installs
   for your account only, with no admin prompt. (Or download the `…-clean.zip`, extract the whole
   folder and run `Axiom Harness.exe`.)
2. Windows may show **"Windows protected your PC"**, because Axiom isn't code-signed right now (see
   [Is Axiom safe?](#is-axiom-safe)). Click **More info**, then **Run anyway**.
3. The first-run guide asks how you want to run AI: on this computer, with Axiom Cloud, with free
   cloud models, or with your own server. For a local model it checks your hardware and downloads
   one that fits.

   <img src="docs/images/welcome.png" alt="First-run guide: choose to run AI on this computer, with Axiom Cloud, free cloud models or your own server" width="560">

   <img src="docs/images/first-run.png" alt="Picking a local model: hardware check and the models that fit this PC" width="560">

4. Open **Chat**, or head to **Workplace**.

**Updates** install from inside the app (Settings › General › Check for updates) and download
only the files that changed, usually a few MB. Your chats, settings and models are kept. Your
data lives in `%LOCALAPPDATA%\Axiom`, never in the install folder, so every new install starts
empty.

**Requirements:** Windows 10 or 11 (64-bit), 4 GB RAM (16 GB recommended for local models),
optional NVIDIA GPU for faster local models.

### Is Axiom safe?

Yes. Releases from V1.18.0 on are **not code-signed**, only because the certificate is a paid
service that isn't being paid for right now. Windows shows its "unknown publisher" warning for any
unsigned app; it doesn't mean anything was found in Axiom.

- **The code is public**, and GitHub builds, tests and packages every release from it with the
  [Release workflow](.github/workflows/release.yml). The logs are on the
  [Actions](https://github.com/YoMosa2009/Axiom-Harness/actions) page.
- **You can check your download.** The release page lists a SHA-256 digest for every file; in
  PowerShell, `Get-FileHash` on your download should print the same value.
- **No admin rights.** Axiom installs only for your Windows account.
- **Updates come only from this repository's releases**, and each download is checked against
  GitHub's size and digest before it installs.

---

## Feedback

- **In the app:** Settings › General › **Send feedback** (adds your app version and recent error
  lines; never your chats, files or keys).
- **On GitHub:** [open an issue](https://github.com/YoMosa2009/Axiom-Harness/issues/new/choose). Issues are
  public, so leave out keys and personal files.
- **By email:** malxshrouds@gmail.com

## Contributing

Fork the repo, work on a branch and open a pull request; every change is reviewed before it is
merged. See [CONTRIBUTING.md](CONTRIBUTING.md). Report security problems privately as described in
[SECURITY.md](SECURITY.md).

## License

[PolyForm Noncommercial 1.0.0](LICENSE): use, study, change and share Axiom for any noncommercial
purpose, keeping the license and copyright notice. Releases before V1.11.0 were published under
CC BY-NC-ND 4.0. The author ([YoMosa2009](https://github.com/YoMosa2009)) keeps the right to
distribute official builds commercially and to run paid hosted services such as Axiom Cloud.
Third-party commercial use needs written permission; see
[CONTRIBUTING.md](CONTRIBUTING.md#licensing-of-contributions).

<div align="center">

Built by [YoMosa2009](https://github.com/YoMosa2009) ·
[MalxLabs.work](https://malxlabs.work) · [Axiominference.work](https://axiominference.work/)

</div>
