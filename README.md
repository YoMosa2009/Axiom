<div align="center">

# Axiom

**A native Windows AI workspace: run models on your own PC, on your own server, or in the cloud.**

![Release](https://img.shields.io/badge/release-V1.18.0-brightgreen)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-blue)
![.NET](https://img.shields.io/badge/.NET-10%20WPF-purple)
![License](https://img.shields.io/badge/license-PolyForm%20Noncommercial-lightgrey)

### [⬇ Download Axiom for Windows](https://github.com/YoMosa2009/Axiom/releases/latest)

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

**Chat.** One conversation with every tool: attachments with previews, web search, a Python
sandbox, calculator, Skills and Plugins, and Persona notes that give the model background about
you. Type `@ProjectCanvas` to render an answer as a live HTML, SVG or Markdown artifact beside the
chat.

![Chat: a reply with a formatted table, and the composer with Skills, Plugins, effort and web search](docs/images/chat.png)

**Workplace.** For work that takes more than one pass. One model list at the top holds the cloud
models, your Hybrid Local server and a local model; each chat remembers the model it used and its
conversation, even after a restart.
- **One agent, start to finish:** it plans, uses tools and checks its own result. Longer tasks get
  a live checklist on the run card, and a "doing now" line says in the model's words what it is
  working on.
- **Talk to it while it works:** a message you send mid-run is read at the next safe point. It can
  change the task, and a question is answered without stopping the work.
- **Agent Access:** a terminal-style agent that runs commands and reads and writes files in a
  folder you pick, following the folder's `AGENTS.md` (or `CLAUDE.md`) if it has one. Every run
  ends with its steps, a file-change summary and one-click **Undo**. You choose Manual (approve
  each change) or Auto.
- **Background browser:** the agent reads, clicks and screenshots web pages in a hidden browser
  inside Axiom, so your screen, your own browser and your logins are left alone. Buttons that look
  like they buy, delete or submit something always ask first.
- **`@ComputerUse`:** drives the desktop with a vision model, checking each action landed. A chat
  panel shows the run as a conversation; add a message while it works, or stop it.
- **Rewind:** go back to before any of your messages and put back the files the agent changed since,
  even after restarting Axiom.
- **Goals:** type `/goal` and a bigger task, and Axiom works on it over several runs until it is done
  or needs you, with Pause and Resume.
- **Build checks:** in Auto mode, before saying it is done, the agent runs your project's own build
  or type check and fixes what it finds.
- **Review with comments:** open a run's changes, comment on any line, and the agent fixes them.
- **Asks when it matters:** when a task is unclear in a way that changes the result, Axiom asks one
  short question with its recommendation, then carries on.

**Skills.** Reusable procedures you attach once, everywhere. Some answer in chat; others produce
a finished artifact, such as a slide deck, a print-ready PDF or a charted report. On small models
Axiom builds the artifact itself from the model's outline.

<img src="docs/images/skills.png" alt="Skills panel: built-in Skills to attach, and Create custom Skill" width="360">

**Effort.** Pick Light to Ultra per message. Higher levels think longer and allow more tool
rounds and time per step. Axiom matches each level to the thinking settings the model actually
accepts: Ultra uses a model's top setting, and lower levels use the nearest one it supports.

**Reply as context.** Right-click any AI reply, or select part of it and press Ctrl+Shift+L, to
attach it to your next message. It shows as a short quote above the input box.

**Themes and shortcuts.** Switch themes in Settings › General without restarting. Ctrl+N starts
a new chat, Ctrl+K searches chats, and Ctrl+/ lists every shortcut.

## Cloud models

| Profile | Model | Use |
|---|---|---|
| **Edios 1.5** | Google Gemma 4 26B A4B (free) | General chat, documents, tools, images |
| **Hepha 2.5 Coder** | NVIDIA Nemotron 3.5 Super VL (free) | Coding, images |
| **DeepSeek V4F 1017** | DeepSeek V4.1 Flash 1017 (your OpenRouter key) | Long context, vision |
| **DeepSeek 4.1F-1017** | DeepSeek V4.1 Flash 1017 (Axiom Cloud; free $1 trial) | Everything, no key needed |
| **Nemotron 3.5 Super VL** | NVIDIA Nemotron 3.5 Super VL (free) | Workplace's default cloud model |
| **Kestral 1** | Your own endpoint | Hybrid Local |

A Workplace run uses the one model you picked for every step, with no silent fallback. The Axiom
Cloud subscription sends each request to the cheapest healthy provider for the model, at fp8
precision or better, and shows your 3-hour and weekly usage on the Usage page.

---

## Getting started

1. Download **`Axiom-Setup-…-win-x64.exe`** from the
   [latest release](https://github.com/YoMosa2009/Axiom/releases/latest) and run it. It installs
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

Yes. Releases from V1.18.0 on are **not code-signed**, only because the code-signing certificate is
a paid service that isn't being paid for at the moment. Windows shows its "unknown publisher"
warning for any unsigned app; it doesn't mean anything was found in Axiom. Earlier releases were
signed, and signing will come back when it's paid for again.

What keeps it safe without a signature:
- **All of the code is here.** You can read every line of what the app does.
- **Releases are built by GitHub, not on a personal PC.** Each release is compiled, tested and
  packaged by the public [Release workflow](.github/workflows/release.yml) straight from this
  repository, and its logs are on the [Actions](https://github.com/YoMosa2009/Axiom/actions) page.
- **You can check your download.** The release page lists a SHA-256 digest for every file. In
  PowerShell, run `Get-FileHash` on the file you downloaded; it should print the same value.
- **No admin rights.** Axiom installs only for your Windows account, and doesn't ask to change your
  system.
- **Updates come only from this repository's releases.** The in-app updater checks each download
  against GitHub's own size and digest before it installs anything.

You can also scan the file with Microsoft Defender or any antivirus before running it.

---

## Feedback

- **In the app:** Settings › General › **Send feedback** (adds your app version and recent error
  lines; never your chats, files or keys).
- **On GitHub:** [open an issue](https://github.com/YoMosa2009/Axiom/issues/new/choose). Issues are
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
