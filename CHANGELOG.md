# Changelog

## [V1.18.0] - 2026-12-21

Faster, cheaper tool use, a free trial, and a reworked @ComputerUse.

### Added

- **Rewind.** Hover over one of your Workplace messages and press Rewind to go back to before it: put back the
  files the agent changed since, remove the conversation from there on, or both. A confirm step lists the files
  first; files you edited yourself since are left alone. Works after restarting Axiom.
- **You see when Axiom compacts.** A long task now shows a "Compacting context" line in the chat while Axiom makes
  room, then how much it saved, and the agent carries on with your task by itself. A model that says the request is
  too long no longer ends the task: Axiom compacts and tries again.
- **Build checks.** In Auto mode, before the agent says it is done, Axiom runs your project's own build or type
  check (dotnet build, npm typecheck or tsc, cargo check, go build, ruff) and gives the agent the errors to fix,
  up to three rounds. The run card shows each check.
- **A map of your project.** The agent starts with a short, ranked list of your project's main files and what
  they define, so it finds the right place sooner.
- **Goals.** Type `/goal` and a bigger task (or pick "Set a goal…" in the + menu), and Axiom works on it over
  several runs until it is done, needs you, or stops making progress. A bar above the message box shows progress,
  with Pause and Resume. A goal that was running when Axiom closed comes back paused.
- **Review changes with comments.** "Review" on a run's changes opens a diff where you click a line (or Shift+click
  a range) to leave a comment. Send them all at once and the agent fixes them and answers each one.
- **Axiom asks when it needs to.** When a Workplace task is unclear in a way that matters, Axiom now asks you on a
  question card with a few choices, its recommendation first, or room for your own answer, and waits. It looks things
  up before asking, never asks for permission to continue, and asks at most once per task on Light and Medium effort
  (twice on High and Extra High, three times on Ultra). "Let Axiom decide" uses its recommendation.
- **Free cloud trial.** New accounts can start a free $1 trial of Axiom's cloud models, valid for 30 days.
- **@ComputerUse chat panel.** Follow the run as a conversation, add a message while it works, or stop it. A
  new pointer and a glow around the screen, in your theme's colour, show when Axiom is in control.
- **Workplace chat reads like a conversation.** The model's answers are plain text in your theme's colours, with
  no bubble; the time and Copy show when you hover. When the model returns its reasoning, a collapsed "Thought for
  …" row above the answer opens to show it. Normal Chat answers are plain text too, and your own messages are
  only as wide as what you typed. While the model thinks, its thinking fills in live instead of a bare timer.
- **No more Setup panel in Workplace.** Workplace always works as the agent, so the Computer Agent on/off switch is
  gone. Choose the model from the list at the top (including a local model file), and the folder, approval and
  attachments from the + menu.
- **Easier to read.** Messages and answers use a larger text size in both chats (Workplace 14, Chat 15.5), and
  your message bubbles have a little more room around the text.
- **Cleaner Chat.** The model name and a slim context meter share one quiet line at the top instead of a card, and the
  edit and copy buttons for your messages sit under the bubble and appear on hover. Messages have more even spacing.
- **A narrower conversation.** Workplace's conversation (700 px) and the chat boxes are capped at a comfortable reading width,
  so your messages and the model's answers no longer sit far apart on wide windows.
- **Talk to @ComputerUse.** Turn on the mic in the Computer Use panel and speak while it works: give updates,
  add tasks or ask questions. Questions get a spoken answer, "stop" ends the run, and tasks you add run next
  instead of being dropped. After a task it keeps listening for a few minutes for the next one. Uses Axiom's
  built-in speech model, so it works offline.
- **@ComputerUse clicks the right control more often.** The model now sees the controls your task names, such
  as a colour swatch or a menu, even in apps with many buttons, and no longer zooms the app when it means to
  look closer.
- **@ComputerUse panel.** Stop now sits next to Send, and checks fold into one row you can open.
- **12 themes.** Switching theme now repaints the whole app at once, including windows and messages opened later.
- **Several look-ups in one step.** Cloud models can run up to six searches, calculations or file reads in one
  request, and a later one can use an earlier result. The Workplace agent can also read several files at once.
- **Your rules stick.** Instructions like "don't use tables" or "keep it short" from earlier in a chat are
  remembered for the rest of it, even after the older messages are trimmed.
- **Pages checked before you see them.** A page or SVG made in Project Canvas is checked for being cut off,
  broken or full of placeholders, and fixed once. A page that shows script errors or scrolls sideways is
  fixed once more.
- Project Canvas: an expand button, a better fit for the requested size, and real PDF export.
- A thinking trace that shows the model's reasoning as it works.

### Changed

- **Downloads aren't code-signed for now.** Code signing is a paid service that isn't being paid for at the
  moment, so Windows may show "Windows protected your PC" when you run the installer: click **More info**, then
  **Run anyway**. The app is built from this repository's public source by GitHub, and in-app updates still check
  every download against GitHub's own digest. See "Is Axiom safe?" in the README.
- **Voice typing.** A microphone button in the Chat and Workplace composers turns speech into text in the prompt
  box as you talk. It uses speech models built into Axiom (Whisper) that run on your PC and come with the app, so it
  works offline and needs no Windows speech settings. It levels quiet microphones and handles room noise, uses your
  graphics card when there is one (Intel, AMD or NVIDIA), and on a PC fast enough finishes each sentence with a more
  accurate model. The button lights up in your theme's accent while listening and plays a short sound when it starts
  and stops. Sending the prompt stops it.
- **Small tasks finish sooner in Workplace.** Extra step budgets and run time now follow the effort level: Medium
  gets one extra budget, not three. An agent that keeps re-tuning the same file after it works is asked to wrap
  up, then stopped with a summary. It also reads and edits files with Axiom's built-in tools instead of slow
  PowerShell commands.
- **3D in Project Canvas.** three.js is built into Axiom, so 3D scenes made in Chat or Workplace render in Project
  Canvas offline. An HTML page opened from disk also loads the scripts, textures and models stored next to it.
- **A cleaner, more Axiom-looking app.** Confirmations and errors now open in Axiom's own dialog instead of the grey
  Windows box. Headings use Axiom's own typeface, the title bar names the chat you have open, the empty chat says
  what you can do, and list rows highlight the same way everywhere.
- **Axiom remembers your projects.** In Workplace, the agent keeps short notes about each project between sessions,
  such as how to build it or a preference you stated. Only a one-line index goes into each run, and a note is read only
  when it matters, so long-term use stays cheap. Keys, tokens and passwords are never saved.
- Cloud chats send the same tool list on every message, which lets providers reuse their cached copy of the
  prompt. With many connectors connected, their tools load only when a search needs them.
- Workplace's task brief now says when the work counts as done, keeps your exact words when the goal had to be
  shortened, and carries the rules you set earlier in the chat.
- Connector actions that send, create or publish something now ask you first, and new items are private by default.
- Models that keep getting one tool wrong now get a short reminder about it.
- After a click in the agent's background browser, the agent gets only what changed on the page.

### Fixed

- **Follow-up messages in Workplace start faster on Hybrid Local and other servers that cache prompts.** The
  project map moved out of the part of the prompt that stays the same, so your server reuses it instead of reading
  the whole prompt again on every message (about 8 s instead of 16 to 20 s on a 30B model).
- **The Workplace agent gets its "finish the whole task" instructions.** They were added too late to reach the
  model, so it could stop early to report progress.
- **Web search answers again when a search engine hangs.** DuckDuckGo stopped answering for a while, and Axiom
  waited out its full time on every search, so questions came back with "no usable results". Axiom now goes with
  the engines that answered and skips one that hangs for a few minutes.
- **Web search keeps names like .NET, C# and C++.** They were dropped from the search, so "the latest version of
  .NET" searched for something else.
- **A reply says which model wrote it.** When the chosen cloud model is busy and another one answers, the reply now
  says so, for example "Hepha 2.5 Coder · Edios 1.5 was busy".
- **A new Workplace session keeps your model.** It used to start with no model chosen, and Send then did nothing;
  now it keeps the model you were using, and Send without a model says to pick one.
- **Undo comes back for an earlier run.** After you undo a later run that changed the same files, the earlier run
  can be undone again.
- **@ComputerUse says when the model can't see screenshots.** When the model's provider has just refused images,
  Computer Use tells you before it starts instead of sending your screen and failing.
- **The Web button in Chat works with screen readers.**
- **A Workplace task that only planned now gets started.** Some models spent a whole step thinking (one spent
  7.5 minutes designing an app), ran out of room before taking any action, and then started the same plan again.
  Now a step that ends with only thinking hands the model back where its thinking ended, and it is told to treat
  that as decided and take the first step. Cloud models also have a thinking budget per step, set by the effort
  level. Hybrid Local steps are never cut off mid-thought: your server would keep generating the abandoned request
  and the next step would wait behind it, so the server's own output limit ends a long step instead.
- **Hybrid Local servers are asked for low thinking in every form they understand** (both enable_thinking and
  reasoning_effort) when thinking is off, and a stalled request is no longer sent a second time straight away.
- **A long file write is no longer thrown away.** A model writing a whole app in one go could hit its output limit
  and lose all of it. Now the complete lines are kept and the model is told the file is incomplete and to continue
  it in parts. Only new files and appends, never edits.
- **Workplace's "what it's doing now" line keeps up.** It used to change once per step, after the model had
  finished the whole step, so a step the model thought about for minutes showed the same line the whole time. It
  now follows the model's thinking as it arrives (a whole sentence at a time, at most every few seconds). The
  status no longer says it is waiting for the server while the model is visibly thinking.
- **A clearer list of what the model did.** The column of green check marks is now one line that sums up the
  run ("Thought 2 times, Edited 1 file, Ran 3 commands") and opens to a row per step, each with an icon for its
  kind (thinking, command, file read, edit, search, web). Thinking rows open to that step's thinking, and the
  list can be opened and closed while the model works and after it finishes.
- **Open the agent's screenshots up close and mark them up.** Click a screenshot in Workplace, or a "Took a
  screenshot" step, to see it full size. Draw, in the toolbar centred under it, gives a red, yellow and blue pen
  with Undo and Redo (Ctrl+Z, Ctrl+Y); once you have drawn, Done attaches the marked-up picture to your message
  (remove it with its x).
- **Axiom checks whether a free cloud model is up.** The model menus in both chats mark a model "down" or
  "unstable" when OpenRouter's own uptime figures show its provider failing, with the figures in the tooltip.
  Computer Use stops before it starts when its model is down, and Workplace warns before a run.
- **Undo any earlier Workplace run**, not just the latest, as long as no later run changed the same files.
- **Small models that only plan get moving.** After a step spent planning without acting, the next request asks
  the model for a tool call outright instead of only reminding it.
- **Lighter screenshots for the agent.** Screenshots go to the model as JPEG instead of PNG, several times smaller
  to upload and decode; the saved file is still a PNG.
- **Fewer repeated checks of a Hybrid Local server.** Its details are re-read at most every 10 minutes, and
  addresses it answered "not found" are not asked again. Testing the connection still checks everything.
- **Workplace works on the C: drive when no folder is chosen.** A new conversation no longer stops with
  "Agent Access needs a place to work"; with no project folder selected, the agent works in the Windows drive
  (normally C:\\). Choose a folder to confine it, or the whole computer to go further.
- **Clearer errors when a model's provider fails.** The message now includes the provider's own reason and says
  when the failure came on a request with an image, since some providers fail on images while text still works.
- **Hepha 2.5 Coder and Edios 1.5 run on models that are up, and both read images.** Hepha's model (NVIDIA
  Nemotron 3 Ultra, free) had stopped answering on OpenRouter, and Edios's (Google Gemma 4 31B, free) kept being
  rate-limited. Hepha now runs on NVIDIA Nemotron 3.5 Super VL and Edios on Google Gemma 4 26B A4B, both free.
- **Skills are used by judgement on capable models.** With a cloud, Hybrid Local or 10B+ local model, attached
  Skills reach the model by subject rather than only when the message contains one of their words (a UI Skill
  applies when it builds any interface), and the model is told that guidance Skills are knowledge to follow, not
  app actions. Skills that do not fit in the prompt can be read with a new use_skill tool in Normal Chat.
  Workplace Single Model now gets the Skills themselves, not just their names. Smaller models are unchanged.
- **A narrower Project Canvas beside Normal Chat.** The side panel takes about 30% of the chat (at most 460 px)
  instead of 40% (up to 640 px). In both chats the canvas has no boxes or tinted edge any more, only a thin line in
  the theme's border colour between it and the chat. Its Preview button and the Copy source / Save row are gone:
  Source switches between the source and the preview, and right-clicking the header copies or saves.
  Expand still gives it most of the window.
- **Screenshots no longer slow down the next step on Hybrid Local.** Each new screenshot used to make Axiom
  drop an older one from the conversation, which changed its middle, so a self-hosted server had to read
  everything after that point again (steps of up to 7.5 minutes on a 30B model). Up to 4 screenshots now stay
  as they are, and older ones are dropped together only after that. Servers and providers that reuse what they
  already read benefit the same way. Each step's log line now includes the server's own timing when it
  reports one (llama.cpp), and how long the first output took.
- **Steps are never lost from a split card.** When the model wrote a longer message mid-run, the steps before
  it were folded into "N earlier actions" for good. That card now keeps every step in its list (closed).
- **No more task-tracker files in your folders.** Workplace kept its task notes (AXIOM_TASK_TRACKER.md and a .bak
  copy) in the folder it was working in, which could be the root of a drive. They now live in Axiom's own data
  folder, and old ones are moved there the next time a session opens that folder.
- **Cloud steps that write files finish.** A cloud model composing a file sends only "still working" signals until
  the file is ready. Axiom gave up after 45 seconds of that and sent the step again from the start, up to six times,
  so the step never finished. With tools in use, cloud models now get the same few minutes the Hybrid server had.
- **Chats follow the reply as it is written.** Both chats keep the newest text in view while the model writes.
  Scroll up to read and it stops; scroll back to the bottom, or send a message, and it follows again.
- The "Working" timer in Workplace no longer keeps counting after an @ComputerUse run ends.
- A message sent while a Workplace step has been working for a while (such as "any updates?") no longer throws that
  step away and makes the model start over. The step finishes and your message is read right after.
- **Workplace reads the files you give it, wherever they are.** In a chat tied to a project folder, files you
  attach, and files or folders you name by full path in your message, can now be read even when they're in
  another folder or on another drive. The agent can read them but not change them.
- **Deleting Workplace sessions.** Each session in the Workplace list now has a "..." button with Rename and Delete,
  as Chat does, and you can delete your last session too (a fresh one takes its place).
- Reply bubbles keep the theme's colours instead of the default ones.
- Web search follows Bing redirect links, keeps quoted phrases, and returns partial results instead of
  nothing when it times out.
- A command that keeps timing out is stopped after two tries instead of being retried for the whole run.
- The Workplace agent can read files you attach, including documents.

## [V1.17.0] - 2026-11-27

Long tasks now get finished. The agent keeps working without you typing "continue", and remembers
what it did.

### Added

- **The agent carries on by itself.** In Workplace, at Medium effort and above, it keeps going while
  plan steps are open, gets more steps while the work is moving, changes approach when it goes in
  circles, and waits and retries when an online or server model is busy. It stops when it needs
  something from you (marked "NEEDS YOU:"), when an action needs your approval, or when you press
  Stop. This can use several times more model requests per task; Light effort keeps the old behaviour.
- **Longer chat replies.** Cloud and Hybrid chat can use up to 40 tool rounds in one reply (was 8),
  and a reply cut off by the length limit resumes on its own.

### Fixed

- Workplace with a local model no longer fails after its first action.
- A follow-up message now carries the earlier steps, with their commands and results, instead of a
  short summary.
- The task tracker marks failed and blocked steps instead of showing them as done, and stays out of
  your project's git commits.
- Long command output keeps its end, where errors are, and large models see more of it.
- Long files can be read to the end.
- A run is no longer ended just because its last steps changed no file.
- Long runs on large models are compacted far less often and keep more recent work.
- Commands that only wrote progress messages are no longer reported as failed.
- The agent can stop programs it started itself, and the other ways of ending a process are now
  reviewed like the usual ones.

## [V1.16.1] - 2026-11-26

A tidier, much smaller message box in Chat.

### Changed

- **A compact Chat composer.** The message box is one line tall and grows as you type, with one
  toolbar row under it: attach, Skills and Plugins on the left; model, effort, Web and send on the
  right. Cloud models moved into a small drop-down, and Stop only appears while a reply is running.

## [V1.16.0] - 2026-11-26

Workplace now has one model list, every chat remembers its model and conversation, and long agent
runs answer you when you check in. Doubled words and cut-off replies are fixed.

### Added

- **Keyboard shortcuts.** Ctrl+N new chat, Ctrl+K search chats, Ctrl+L message box, Ctrl+B
  sidebar, and Ctrl+/ shows the full list.

### Changed

- **Cleaner messages.** Replies have calmer spacing, headings, code blocks and tables.

- **One model list in Workplace.** Cloud models, your Hybrid Local server and a local model are now
  in one list at the top of Workplace; picking one switches to it. The Cloud On/Off button, the
  "Use Hybrid Local" button and the Builder + Critic mode are gone: Workplace always runs a single
  model.
- **Chats remember their model and conversation.** Reopening a Workplace chat (or restarting Axiom)
  brings back the model it used, and the model sees the earlier conversation again instead of
  starting from nothing.
- **DeepSeek V4F 1017.** The "Threnody 1.0" model is now shown and used under its real name,
  DeepSeek V4F 1017 (DeepSeek V4.1 Flash 1017). Older chats switch over by themselves.
- **Context panel shows real numbers.** It uses the size the provider reports for the last step,
  updates while the model works, and keeps its numbers after a restart. It says whether a figure is
  measured or estimated.

### Fixed

- **Doubled words in the agent's output** ("statsstats", "andand"). Some providers send the
  model's reasoning twice in alternating pieces; it is now read once.
- **Answers that were cut off or vanished.** When you ask "any updates?" mid-task, the agent's reply
  now appears in full in the chat instead of as one shortened line that the next step replaced.
- **Long silent waits.** The agent no longer waits in 10-minute sleeps where it cannot hear you;
  waits stop as soon as you send a message, and it is asked to tell you what it is waiting for.
- **Wrong model name.** The agent is told which model it is, so it stops claiming to be another
  company's model.
- **Clearer errors.** A rate limit, used-up quota, too-long context or sign-in problem stops the run
  with a plain explanation and what to do next.
- **Subscription routing.** Axiom subscription requests now go to the cheapest healthy provider for
  the model (with a price cap and automatic fallback) instead of one fixed provider.

## [V1.15.0] - 2026-11-26

You can now see what the model is doing as it works, talk to it mid-task, and it browses without
taking over your screen. Updates download only what changed.

### Added

- **"Doing now" line.** While the agent works, its run card shows a sentence and a half in the
  model's own words about what it is doing and why ("Reading the Wikipedia article to confirm the
  bound."), under a compact list of its steps. Normal chat shows the same line while a model uses
  tools. Small local models get a plain description of each step instead.
- **Talk to it while it works.** In Workplace, a message you send during a run is read at the next
  safe point. If the agent is still thinking, it pauses that thought and reads your message right
  away; if it is in the middle of writing a file, it finishes that first. Your original task is
  kept: the message adds to it or changes it, and a question is answered without stopping the
  work. This now also works in council and Single Model runs, where your message joins the next
  step, and a message that arrives as a run ends runs straight after it.
- **Browsing in the background.** When the agent opens a web page to read it, click through it or
  take a screenshot, it uses a hidden browser inside Axiom. Your screen stays on Axiom and your own
  browser, tabs and logins are never touched. The agent only opens your browser when you ask it to
  show you a page.
- **Smaller updates.** Updates now download only the files that changed since your version
  (usually a few MB instead of about 380 MB). Every file is checked against the release before it
  is used; if anything does not match, Axiom downloads the full update as before. New installs
  still use the full installer.

### Changed

- **Thinking that fits each model.** Axiom now reads from OpenRouter which models always think and
  which thinking levels each accepts, and matches your effort level to them: Ultra uses a model's
  top setting (for example `max` or `xhigh`), lower levels are fitted to the nearest level the
  model accepts, and a model that cannot stop thinking is given a short think instead of an error.
  Hybrid Local servers whose chat template has a thinking switch are told to skip thinking at
  Light and Medium. Agent Access now uses the model's thinking from High effort, like Normal chat.
- **Axiom Cloud.** DeepSeek 4.1F-1017 uses its maximum thinking at Ultra. The Usage page shows
  "Not active" or "Unknown" instead of a misleading "0% used" when you are signed out, not
  subscribed, or usage could not be loaded.
- **New app font and clearer agent cards.** The app uses the Geist font throughout. Agent cards
  show your theme colour and the model's name instead of a green "Agent" label, and Hybrid Local
  shows the name of the model you imported.

### Fixed

- The agent was stopped as "repeating the same action" when it looked at a web page again after
  clicking on it. Looking again after something changed no longer counts as a repeat.
- "Read the page" without an address now reads the page the agent has open, instead of failing.
- Browser steps showed as "Browser (inspect): a command"; they now say what happened.
- In Auto mode, clicks in the background browser no longer wait for your approval. It has no
  logins or data of yours. Buttons that look like they buy, delete or submit something still ask,
  and Manual mode asks for every button.
- A screenshot of the page the agent has open now shows it as it is after its clicks, not freshly
  reloaded.
- If you install a font for your account from another drive, Axiom now finds it.

## [V1.14.0] - 2026-11-25

Agent Access keeps a live plan you can follow, stays on track through long runs, lands more of its
edits, and uses each model's recommended settings.

### Added

- **Project instructions for Agent Access.** If the folder you give the agent has an `AGENTS.md`
  (or `CLAUDE.md`), the agent reads it and follows its build, test and style rules. It is treated
  as project notes: it can never override what you asked for. Small local models get only its
  headings and bullet points; the smallest models skip it.
- **Syntax check after edits.** When the agent writes or edits a JSON or XML file (including
  `.csproj` and `.xaml`), Axiom checks it right away and tells the agent the line of any error.
- **Prompt cache in the speed readout.** When the provider reports it, hovering the reply speed
  shows how much of the prompt was served from its cache.
- **A live plan for longer agent work.** For tasks of three or more steps the agent keeps a short
  checklist that you see at the top of its run card, with the current step in bold and finished
  steps crossed off. It is also saved in the task tracker and carried into your next message. If
  the agent tries to finish with steps still open, it is asked once to do them or say why not.
- **Long runs keep their thread.** When a run's history gets close to the model's limit, Axiom
  shortens old steps first. If that is not enough, cloud, Hybrid Local and 10B+ local models write
  a short checkpoint of the goal, decisions, progress and errors; smaller models get a summary that
  Axiom writes itself. The list of changed files always comes from Axiom's own record, not the
  model's memory. Before, the oldest steps were simply cut off, sometimes including the task.
- **Model-specific settings.** Axiom now knows the recommended sampling for several model
  families (Qwen3, Qwen3.6, Qwen3-Coder, Gemma 4, GLM-4.7, Devstral, Mistral Small 3.2 and
  DeepSeek R1 distills), taken from each model's own card. Agent Access on a local model and
  Hybrid Local servers use them; models not on the list behave exactly as before. You can add your
  own entries in `model_settings.json` in your Axiom data folder.

### Changed

- **Edits land more often.** When the agent's `edit_file` text differs from the file only in
  spaces, indentation or curly quotes and dashes, Axiom still finds the one matching place and
  keeps the file's indentation. Text that matches several places is still refused, and a miss now
  shows the closest lines so the next try can copy them exactly.
- **Long command output keeps its end.** Build and test logs are shortened from the middle, so
  the error and the summary at the bottom reach the model.
- **DeepSeek thinking with tools.** On Extra High and Ultra, Axiom Cloud and Threnody get their own
  reasoning back with each tool result, as DeepSeek expects.
- Retries after a failed or rate-limited request wait a little longer each time, with some
  randomness, and stay on the same model.
- Workplace's message box shows a hint when empty, and its Send button is dimmed until you type.
- Settings > Connectors lists only the services you have connected under "Active services".
- Settings > General no longer shows developer build instructions.

### Fixed

- @ComputerUse no longer stops on its first step with "The work window could not be captured
  behind Axiom". It now asks to bring the app to the front instead.
- Agent Access no longer spends its first steps calling `recall_context` again and again; after
  three in a row it is told to get on with the work.
- A page screenshot of a local server that was still starting is retried once, and a failure says
  to check the server.
- Pressing **New chat** while already on an empty new chat no longer adds another empty chat.
- The Processing Mode list in Settings lines up with the rest of the page.
- In Cloud mode, Settings > Inference labels the second slider Top-P (the value it shows), not Min-P.
- Workplace setup no longer says "Every folder on this computer is reachable" while the computer
  agent is off.
- Screen readers now get names for Chat's Send, Skills and Plugins buttons.

## [V1.13.0] - 2026-11-24

Agent runs no longer stop after three minutes, effort levels now improve the result instead of
adding a commentary, and you can quote part of a reply in your next message.

### Added

- **Attach a reply as context.** Right-click an AI reply in Chat or Workplace and choose **Attach
  selection as context**, or select text and press **Ctrl+Shift+L**. The quote appears above the
  input box (remove it with ✕) and is sent with your next message. The same menu has **Copy**.
- **Ultra fresh review (Agent Access).** When the agent says it is done, the same model reads your
  request and the changed files in a fresh context; real problems it finds go back into the run to
  be fixed.

### Changed

- **The Critic is gone from Extra High and Ultra.** Research shows a model commenting on its own
  output rarely improves it, while checks against real evidence do. Now:
  - Extra High: Workplace answers are checked by Axiom (code checks, sandbox and acceptance runs,
    whether the request is covered, page validation) and fixed when a check fails. Agent Access must
    check its changes (run them, open them or read them back) before it can finish.
  - Ultra: the same, plus a fresh review of the result on models of 4B and up.
- **No more "did not finish within 3 minutes".** An agent step is stopped only when the model has
  been silent for a long time (4 minutes in the cloud, 8 on your own server) or runs past a limit
  that grows with effort (10 to 25 minutes). A slow step no longer ends the run: the agent is asked
  to continue in smaller steps, and only two slow steps in a row pause it.
- The agent can open a page it just built (a local `.html`, `.svg` or `.pdf` file) in your browser
  to check it, without starting a web server first.
- Agent Access reminds the model to start building after many steps with nothing written, points
  failed `python -c` one-liners to a script file, and runs its disk check on the finish tool too.
- Local Qwen3 models in Agent Access use the sampling temperature Qwen recommends (0.6); near-greedy
  decoding made them repeat themselves.

## [V1.12.0] - 2026-11-23

The first code-signed release: Windows no longer shows "Windows protected your PC" when you install
Axiom. The app now starts as **Axiom Harness.exe**, and it brings an optional Axiom Cloud plan,
steadier Workplace agents and a cleaner look.

### Added

- **Code-signed downloads.** The installer and the app are signed through Azure Artifact Signing,
  so they install without the SmartScreen warning.
- **Axiom Cloud (optional, $9/month).** A managed cloud model (DeepSeek 4.1 Flash) with a monthly
  allowance, for Chat and Workplace, set up from the first-run guide or Settings › Cloud AI. Local
  models, your own server and your own OpenRouter key keep working without it.
- **Usage in Settings.** A Usage tab shows your current session window and weekly usage.
- **File changes and Undo in Workplace.** Replies that edited files end with a short panel: lines
  added and removed, the files touched, a diff view, and one-click Undo for the latest Agent run.
- **Project Canvas previews** for Markdown, JSON, XML, YAML, CSV, HTML, SVG and source files, with
  clickable file links under Workplace replies.
- **Persona notes in Chat** as background about you, with a switch to keep them local.
- **Anonymous diagnostics** (errors, crashes and usage counts, never your chats, files or keys), on
  by default with a switch in Settings › General. See [PRIVACY.md](PRIVACY.md).

### Changed

- **New executable name:** `Axiom Harness.exe`. Start menu and desktop shortcuts point to it.
  `Malx_AI.exe` stays in the folder for now so older copies can update.
- **Workplace run cards** look the same in every mode: each lists its tools under
  "N steps · View activity" and shows what it is doing while it works.
- **Browser actions** never press payment or account-closing buttons (the agent tells you which one
  to press), and delete/send/submit-style buttons come with a warning in the approval prompt.
- **Workplace cloud model** is NVIDIA Nemotron 3.5 Super VL (free), after OpenRouter withdrew the
  previous one.
- **Effort levels** say what each one does. Extra High and Ultra give thinking more room, and Hybrid
  Local servers that support it get a matching thinking budget.
- Larger chat text, a Project Canvas that explains itself when empty, restored Windows title-bar
  buttons, and notifications for finished Agent Access and Computer Use runs.
- Command Review's **Auto-Review** decides safe project commands for you; **Review Every Command**
  still asks each time.

### Fixed

- Small local models in Agent Access now use browser actions and Skills correctly instead of
  falling back to shell commands.
- Browser clicks were sometimes refused as "page changed" when only the page title changed, and a
  filled text field could be reported as empty.
- Long local chats at High effort and above could overrun the context window.
- A cloud model that was withdrawn is reported plainly instead of retried.
- Commands no longer wait for their full timeout when a launched program keeps the output open.
- Settings no longer lets clicks fall through to the window behind it.
- Computer Use follow-ups keep their earlier goal and result.

## [V1.11.0] - 2026-10-10

A one-click installer, feedback that goes straight to the developer, GitHub issues, and an open door for contributors.

### Added
- **Windows installer.** Each release now includes `Axiom-Setup-…-win-x64.exe` next to the ZIP. It installs Axiom for your Windows account only (no administrator prompt), adds it to the Start menu (and the desktop if you like), closes a running Axiom first, and appears in Windows **Settings → Apps** for uninstalling. Uninstalling keeps your chats, settings and models. In-app updates keep working as before; the ZIP is still there for people who prefer it.
- **Send feedback now sends directly** to the developer, with no email app needed. If sending fails (for example while offline), it still falls back to a ready email.
- **Post feedback as a GitHub issue.** The Send feedback dialog can also open GitHub's issue form with your report filled in, for people who want to follow the conversation publicly. The repository now has bug report and feature request forms.

### Changed
- **New license: PolyForm Noncommercial 1.0.0** (was CC BY-NC-ND 4.0). Axiom stays free and noncommercial, and you may now change it and share your changes for noncommercial purposes, which is what makes outside contributions possible. See README › License.
- **Contributions welcome.** The repository has a contributing guide, a pull request template and a security policy. Every pull request is built and tested automatically and needs the maintainer's approval before it can be merged.

## [V1.10.0] - 2026-10-09

A first-run guide that picks a model for your computer, Send feedback, one-click undo for Agent Access, a reply-speed readout in every mode, and a redesigned sidebar.

### Added
- **First-run guide.** On a new install Axiom asks how you want to run AI: on this computer, with free cloud models, or on your own server. For a local model it checks your processor, memory and graphics card, rates each downloadable model ("Fast: fits on your graphics card", "Runs on your processor", "Too large for this computer"), recommends the largest that runs well, and downloads and loads it with a progress bar. Cloud and server choices open the right Settings page with the cursor in the key field. **Download a model** in the sidebar reopens the model page any time. Recommendations now use your graphics card's full memory rather than whatever happened to be free at that moment.
- **Send feedback or report a problem** (Settings › General). Choose problem, idea or something else, write a message, and optionally add your email for a reply. Technical details (app version, Windows version, hardware, mode, recent error lines) can be included, with a preview of exactly what will be sent. API keys, tokens and your Windows user name are scrubbed out; chats and files are never included. The report opens as a ready email to the developer, with the full text also on your clipboard.
- **Undo for Agent Access.** After a run that changed files, a bar above the message box says what it changed ("The agent changed 1 file and created 2 files") with **Undo these changes**. Undo puts each file back the way it was before the run and removes files the run created, plus any folder it made once that folder is empty. Nothing is destroyed: the run's versions are moved to a folder you can open. A file you edited yourself after the run is left alone and listed. Changes made by commands the agent ran (installs, deletions) can't be undone this way.
- **Reply speed in every mode.** Chat (under the context meter) and the Workplace header now show the reply in progress or the last one, for example "31 tok/s · 412 tokens", the same way for Local, Cloud and Hybrid Local. Hover for details: time to first text and whether the count is exact. Hybrid Local servers don't report token counts, so those are estimated from the text and marked "~". This replaces the "Tokens / Speed" pop-up that local replies used to show.

### Changed
- **Redesigned sidebar** for Chat and Workplace. Both now share one layout: a **New chat** / **New workplace** button, search, the list, and a short footer (Download a model, Import a model file, Settings). Chats are grouped into Pinned, Today, Yesterday, Previous 7 days, Previous 30 days and Older. Each item has a ⋯ menu (also on right-click) to rename, pin or delete it, so the separate Delete buttons are gone. Workplaces can now be renamed and searched, and the collapsible "Workplace Chats" header and the empty gap above the list are gone. Deleting asks first.

### Fixed
- Agent Access: when older steps were summarised to save space, a step that never ran (refused, blocked as a repeat, or declined by you) could be summarised as if it had, for example "[Wrote C:\Windows\x.txt]". These now keep their real outcome.
- Choosing a chat while search results were showing could throw an error.
- The highlighted chat or workplace now follows theme changes correctly.

## [V1.9.14] - 2026-10-01

Very small local models (under 4B, for example Qwen3 0.6B) now produce real slide decks, charts, and documents in Project Canvas.

### Fixed
- **Small local models never delivered a slide deck or visual.** Asked for a presentation, a 0.6B model wrote bullet points ending "Let me build the deck."; asked again with @ProjectCanvas, it made up Python code. Small models are no longer asked to write HTML. They now get one short, plain format to fill in (a title, then slides with points, or rows of chart data), shown next to the request with a worked example, and Axiom designs the finished deck or chart itself. In testing with Qwen3 0.6B, 15 out of 15 attempts produced a working deck or chart; before, none did.
- **Follow-ups like "@ProjectCanvas" or "it must be an actual visual" lost the topic.** They named no deliverable, so no Skill matched and the small model received the long instructions written for large models. A follow-up now carries over the deliverable and topic of the request it refers to.
- **Small models copied their own earlier wrong answers.** Their previous replies are no longer fed back to them on a canvas turn, and sandbox/Python tool instructions are left out, since tiny models copy them instead of using them.
- **Replies in the wrong shape are rescued.** Bullets with bold lead-ins ("**Solar power** converts…"), slides headed with "TITLE:" instead of "SLIDE:", chart rows without a header line, and plain bullet lists are all turned into slides or charts instead of producing nothing.
- When Axiom builds a deck from a small model's outline, the chat shows a short "Here's your deck" reply instead of repeating the outline text.
- Small models get a larger output budget and steadier sampling for these turns, so decks are no longer cut off part-way.

## [V1.9.13] - 2026-09-26

Agent Access takes corrections mid-run, never hangs silently after a Stop, and keeps a copy of any file it overwrites.

### Fixed
- **Agent Access stuck on "Starting..." after a Stop (Hybrid Local).** A self-hosted server keeps generating the reply you stopped after the connection closes, so the next run waited behind it with no explanation. The run card now shows what it is waiting for, live (for example "Waiting for your Hybrid Local server: it is still finishing the reply that was stopped"), and Hybrid Local turns use a smaller output budget so a stopped turn frees the server sooner.
- **Correcting a running agent.** You no longer need to press Stop to add or change something: type while the agent works and press Send (or Enter). The message reaches the agent at its next step and takes priority over earlier instructions; the chat shows your message in order, with the run continuing in a new card below it. A message sent together with a Stop starts the follow-up right away.
- **The agent overwrote files in an existing project.** Asked to make something new on a drive, it wrote into an unrelated project folder there. New work now goes into a new, descriptively named folder, and before the agent changes any file that already existed, Axiom saves a copy (in the AgentBackups folder, kept for 14 days) and says so in the run's answer.
- **Bash commands on Windows.** The agent is told the shell is Windows PowerShell 5.1, and a failed bash-style command (`ls -la`, `2>/dev/null`, `&&`, `/mnt/f`) comes back with a hint showing the PowerShell form.
- A follow-up after a stopped run is treated as a correction to the task (for example a different folder), instead of being told to keep editing the existing files.
- "Already processing..." went only to the notification bell; it now appears in the chat.

## [V1.9.12] - 2026-09-26

Agent Access works like a terminal coding agent, @ComputerUse runs and reports in the chat, and the Workplace cloud mode moves to one vision-capable model.

### Changed
- **New Workplace cloud model: Dots Studio Dots3-Note Preview (free).** Poolside Laguna M.1 was removed from OpenRouter's free catalog, and the Workplace had been falling back to models that cannot see images (so every Computer Use screenshot failed with "No endpoints found that support image input"). The Workplace now runs on exactly one model, with no silent fallback to another: Dots3-Note, a 280B mixture-of-experts model (16B active) with text and image input, a 512K context window, and training aimed at coding, tool use, and long-horizon agent work.

### Fixed
- **Agent Access stalling after one or two steps on "Thinking".** Each agent turn was a single blocking request, so a turn that wrote a whole file showed nothing for minutes and then hit a timeout or the output limit. Turns now stream, with a larger output budget. A file write cut off at the output limit (seen as "invalid tool call arguments ... unexpected end of JSON") is no longer resent identically three times: the agent is told to write the file in parts with the new `append_file` tool. Rate limits wait for the provider's suggested delay, and a used-up daily quota stops the run with a clear message instead of retrying.
- **Agent Access shows its work live.** Each run is one Agent card in the chat that fills in as it works (every step with ✓ or ✗ as it finishes), then becomes the final answer with the step list underneath. The activity line shows a running timer and the size of a file as it is being written.
- **Agent Access checks its result before finishing.** A summary that lists files that were never written, or a page that links to missing files, is sent back to the agent to fix before the run ends.
- **@ComputerUse appeared to do nothing ("Relay: Idle").** Its messages, including the reason a run cannot start and its final result, went only to the notification bell. They now appear in the chat as an Agent card, and problems that need your attention appear as a Notice card. Agent Access errors are shown the same way.
- **Agent commands containing double quotes were mangled.** `run_command` wrapped each command as `-Command "..."` with backtick-escaped quotes, which Windows does not honour, so any quoted path (for example `Start-Process "C:\site\index.html"`) failed with "cannot find the file specified". Commands are now passed with `-EncodedCommand`, byte for byte.
- **Agent retry cycles.** Alternating loops (rewrite a file, rerun the same failing command, repeat) got past the repeat guard and used up the whole step budget. The same exact call is now blocked after it has run twice in a task, and the run stops if the agent keeps insisting.
- **@ComputerUse declared "take me to Microsoft Edge" done without doing anything** when Edge was already open behind another window. Opening or switching to an app now completes only when that app is actually in front.
- **@ComputerUse refused a vision model** when the OpenRouter model catalog had not loaded yet (it guessed from the model name). The catalog is loaded first, and the Workplace model is known to accept images.
- The agent's instructions now follow the terminal-agent pattern: look first, build the complete result, verify it, keep going until done, then summarise what was built and how to open or run it.

## [V1.9.11] - 2026-09-25

In-app updates keep working when the configured update drive is disconnected.

### Fixed
- **"Update download failed" when AXIOM_UPDATE_DIR points to a missing drive.** Axiom created the configured download folder before checking whether it was usable, so a redirect to an unplugged drive (for example an external or USB disk) failed every update with "Could not find a part of the path". The updater now checks the drive first and falls back to the normal profile folder, and it stages the update next to wherever the download actually landed.

## [V1.9.10] - 2026-09-25

Project Canvas deliverables fit cleanly, the chat answers conversationally instead of rendering the artifact inside the message, and the composer stays tidy when the canvas is open.

### Fixed
- **Canvas artifacts cut off on the right.** Print-style pages (fixed 8.5in / 210mm widths), fixed-size slide stages, and wide tables are now zoomed to fit the Project Canvas pane, re-fitting as the pane is resized. Content hidden on purpose (off-screen slides, drawers) no longer causes sideways scrolling. The fit logic now lives in the document head, so a reply cut off mid-markup can no longer disable it. Applies to Normal Chat and Workplace.
- **The artifact rendered inside the chat bubble.** When a reply's deliverable goes to Project Canvas, the bubble shows the model's own short message about what it made (or, if it wrote none, a reply naming the artifact's real title) plus an **Open in Canvas** button. While it generates, the bubble shows the lead-in and a progress line instead of raw source. The same applies to any assistant reply that is a bare HTML document, including chats saved before this update, for local, Hybrid Local, and cloud models. The full source stays in the conversation, so follow-up edits still work.
- **Empty strip above the Project Canvas.** The canvas pane now runs the full height of the chat view beside the model/context header instead of starting below it, and the dead band between the last message and the composer is gone.
- **Messy composer with the canvas open.** The tool row no longer wraps "+ / Skills / Plugins" onto ragged lines. It steps from full labels to icon-only buttons to a clean two-row layout as space shrinks, and the canvas header moves its buttons below the title instead of clipping it.

### Changed
- **Icon message actions.** The text buttons under chat messages (Edit & Resend, Regenerate, Retry with another model, Open in Canvas, Pin, Branch, Copy) are now minimal line icons with tooltips and accessible names, with a soft hover highlight.
- Skill and @ProjectCanvas prompts ask the model to open with one or two conversational sentences before the artifact and to avoid fixed page widths.
- Workplace canvas notices use the same conversational reply instead of "generated a renderable HTML Preview".

## [V1.9.9] - 2026-09-24

Reliable tool use in Cloud and Hybrid Local: Skills, Plugins, and "make me…" requests no longer freeze on "generating" or stop at the model's opening sentence.

### Fixed
- **Endless "generating" when a model used a tool (Cloud & Hybrid Local).** The embedded Python runtime was started on a background thread that kept the interpreter lock forever, so the first `run_python` call (which Skills, Project Canvas, and most "make/build" requests trigger) blocked the turn indefinitely while the model sat idle. The lock is now released after start-up, and Python session setup/cleanup are time-bounded so a stuck script can never hold a chat turn hostage. This also unblocks Workplace, whose Python calls queued behind the stuck session.
- **Hybrid Local stopping at "I'll build this…" with nothing made.** Self-hosted gateways send SSE `: keep-alive` lines while the model composes a tool call. Axiom mistook them for a non-streamed reply and discarded the rest of the stream, losing the tool call and the entire deliverable. Keep-alive and other SSE control lines are now skipped.
- **Models building the deliverable inside the Python sandbox.** Some models tried to write the HTML/report to files from `run_python`, pass after pass. The tool contract now states that the sandbox is for computation only, duplicate tool calls are suppressed, and after the grounding round of a Skill/Project Canvas turn (or a few sandbox runs on any turn) the model is steered to write the final answer.
- **Free-tier outages ending tool turns mid-way.** When every OpenRouter fallback fails at once (rate limit or "provider overloaded"), Normal chat now waits briefly and retries the chain once before reporting an error.

## [V1.9.8] - 2026-09-21

Workplace attachment composer clearance, Ctrl+V image/file pasting, Agent Access design vision, shell execution normalization, and repetitive command loop guard.

### Added
- **Workplace Attachment Tray Lifecycle.** Newly attached files and images are tracked as pending and automatically cleared from the prompt type box when the message is sent, while remaining in conversation context and knowledge retrieval.
- **Ctrl+V Pasting for Images and Files in Workplace.** Pressing `Ctrl + V` in the Workplace prompt box reliably pastes screenshots, images (PNG/Bitmap/DIB), and copied files directly into the attachment tray.
- **Vision Integration in Agent Access.** Cloud and Hybrid Local agent runs now supply image Data URLs and full disk file paths to models so vision-capable models can see attached designs, mockups, and diagrams.
- **Repetitive Tool Call Guard.** The agent session loop detects repeated identical tool calls, warns the model on consecutive duplicate actions, blocks redundant 3rd attempts, and prevents infinite loops.
- **Shell Command Normalization.** `run_command` automatically unwraps redundant outer `powershell -Command` or `cmd /c` wrappers, eliminating escaping artifacts such as trailing backticks on folder names.
- **Directory Creation Idempotency.** `run_command` treats directory creation commands targeting folders that already exist as success rather than an error, preventing models from retrying folder creation.

## [V1.9.7] - 2026-09-21

Agent Access anti-redundancy, Council Mode synergy, Workplace token tracking accuracy, Enter-to-send, and grounded tool feedback.

### Added
- **Council Mode & Agent Access Synergy.** When Agent Access is active in Council Mode, the council roles seamlessly collaborate: the Architect formulates an actionable execution blueprint (identifying dependencies to pre-check and target files to edit), the Builder executes the machine agent tools, and the Critic audits the execution outcome for requirement fulfillment and environment discipline.
- **Persistent Verified Dependency Tracking.** Successful dependency checks (`python -c "import <pkg>"`, `pip show`, etc.) and installations are tracked across multi-turn sessions so the agent remembers which tools are already verified and never re-installs them.
- **Accurate Real-Time Token Tracking.** Included assistant turns and accumulated tool exchanges in Workplace token calculations, and hooked runtime token usage reporting from model completions to the indicator bar to eliminate the `Agent 24 / 247K` discrepancy.
- **Grounded Tool Execution Feedback.** `run_command` now returns explicit exit codes, duration in milliseconds, separated stdout and stderr, and non-empty confirmation. `write_file` and `edit_file` verify changes on disk and report file size and line counts.
- **Dynamic History Message and Character Scaling.** Removed the rigid 24-message cap and 48KB budget in cloud and custom endpoint conversations, scaling dynamically up to 120 messages and 800,000 characters based on context capacity.
- **Increased Local Generation Limit.** Raised the maximum generation limit for local GGUF models from 900 to 2048 tokens to eliminate truncated code writes.

### Fixed
- **Redundant Re-downloading / Re-installing in Agent Access.** Added pre-check instructions requiring models to test if packages or tools already exist before installing, and preserved project context on follow-up turns (e.g. "make the blocks blue") so existing files are edited in-place instead of re-installing dependencies from scratch.
- **Workplace Enter Key Submission.** Pressing Enter in the prompt box now immediately sends the chat query, while Shift + Enter inserts a newline.
- **Standard Input Broken Pipe Race Condition.** Resolved an issue where closing standard input prematurely on process start could cause PowerShell startup aborts under heavy system loads.

## [V1.9.6] - 2026-09-21

Agent continuation, dynamic step scaling, tool execution robustness, and Workplace attachments.

### Added
- **Multi-turn agent continuation.** When an agent finishes its allotted steps or pauses, responding with "continue", "keep going", "proceed", or follow-up directions seamlessly resumes the ongoing task with full memory of the original goal, touched files, and prior tool outcomes.
- **Dynamic step limit scaling across all model tiers.** Substantially increased step limits across all effort levels: Ultra mode now provides up to 128 steps (over 5x increase from 24) on Cloud and 10B+ models, 96 steps on 4B–10B, 52 steps on 1B–4B, and 26 steps on Sub-1B models, with proportional increases across Light, Medium, High, and ExtraHigh.
- **Workplace prompt toolbar attach button.** Added a minimal "+" attachment button directly beside the Effort selector in the Workplace toolbar, supporting images, code, text, PDFs, and Office documents.
- **Direct clipboard paste for screenshots and files.** Pressing Ctrl+V in the Workplace prompt box or Normal Chat immediately attaches clipboard images (saved cleanly to PNG) and file drops without opening File Explorer. Attached documents and images are indexed and made visible to the agent loop.
- **Observation compaction.** In multi-step agent runs, recent tool exchanges are preserved at full fidelity while older observations are automatically compacted to prevent context bloat and context rot.

### Fixed
- **Agent amnesia after step limits.** In previous versions, replying "continue" after hitting the step limit started a blank session with only the word "continue", causing the model to forget the task completely and prompt the user for instructions.
- **CRLF vs LF line-ending mismatches in file editing.** `edit_file` now normalizes newline formats between Windows line endings and model outputs, preventing failed replacements on Windows source files.
- **Tool calling flexibility.** Added argument aliasing for common parameter synonyms (`path`/`file`, `command`/`cmd`, `pattern`/`query`) across model families, and added parsing support for `<tool_call>` tag blocks and stringified JSON arguments.

## [V1.9.5] - 2026-09-21

Agent Access works. It did not in V1.9.3 or V1.9.4.

### Fixed
- **Agent Access could not reach the machine at all.** In cloud mode the model answered "I
  can't open Notepad - I'm running in a cloud environment without access to your local
  machine" and never attempted a tool call. The agent had been borrowing the Workplace council
  executor as its model transport, and that path rewrites the system prompt with council role
  identity and advertises a different tool set (web_search, run_python, calculate) as the
  provider's native tools. The agent's own instructions arrived as buried prose describing
  tools the transport never offered, so the model used what it could see - none of which
  touches the machine - and correctly reported that it had no access
- The agent now owns its transport. Cloud and Hybrid Local send the agent's tools as real
  function definitions and read structured tool calls back; local GGUF models keep the text
  protocol, since they have no tool-calling channel
- **A dropped turn ended a run with a false "Done."** A completion with neither a tool call nor
  any text was treated as the final answer, so a run could finish instantly having done
  nothing - indistinguishable from the agent refusing to work
- **A dropped connection abandoned a run mid-way**, leaving the machine half-changed with no
  summary. Both failures are now retried at the transport with 1s/2s backoff, three attempts
  per turn, with the session tolerating a turn that still fails and reporting honestly when
  several do

Measured against a live cloud model on a two-step goal (write a file, read it back, report a
line), six runs back to back: 6 of 6 succeeded. The same check failed 1 in 2 beforehand.

### Changed
- **Codebase Edit Access is gone.** Agent Access replaces it: instead of enabling access,
  connecting a folder, and reviewing a patch, the agent reads and edits files directly. The
  sidebar panel and its handlers are removed; the Project Canvas header keeps Accept / Reject /
  Undo for patches the council pipeline still produces
- The running-step indicator above the composer is now a small bordered chip instead of text at
  55% opacity, which was effectively invisible against the composer

## [V1.9.4] - 2026-09-20

Project Canvas can present files the model writes.

### Added
- **Files in Project Canvas (Workplace only).** Put `@ProjectCanvas` in a Workplace prompt and
  ask for a file -- "make me a requirements.txt", "a docker-compose.yml", "the results as a csv"
  -- and the Builder's file is presented in the canvas under its real name, with the pane
  sliding open on its own
- The requested file is recognised either from a filename you wrote (`App.config`,
  `docker-compose.yml`) or from a bare format ("as markdown", "a csv file", "in json format")
- Presentation follows the format: CSV and TSV render as tables with quoted values kept intact,
  Markdown renders, HTML and SVG keep their visual preview but carry the real filename, and
  every other text format gets a monospace view. Each one shows a header with the filename and
  line count
- Save now offers the model's own filename (`inventory.csv`) instead of the generic
  `project-canvas-artifact.md`
- Works on Local, Hybrid Local, and Cloud, and at every model size: the file instruction is a
  flat `FILE: name.ext` header above a fenced block, shortened further for sub-4B models. Axiom
  also accepts the shapes models reach for on their own -- `**FILE:**`, `FILENAME:`, `PATH:`,
  and filenames in the fence info string

### Fixed
- A requested plain-text file produced nothing renderable at all. The document detector only
  recognised Markdown structure (three headings, or a table), so a `.txt`, `.json`, `.csv`, or
  source file fell through it and the canvas stayed empty
- The Project Canvas pane no longer stays collapsed when a run produces something to show

### Changed
- Image and other binary formats are refused with an explanation naming the format, rather than
  silently producing nothing. `.png`, `.pdf`, `.xlsx`, archives, audio and video are all covered

## [V1.9.3] - 2026-09-20

The Computer Agent: the Workplace model can now operate the machine directly.

### Added
- **Computer Agent.** Enable it in the Workplace sidebar and the model works like a terminal
  coding agent: it runs commands, reads and writes files, lists directories, and searches the
  disk, then answers from what it actually found. Replaces the narrower "connect a repo or a
  folder" framing of Codebase Edit Access, which stays available for patch review
- Seven tools, the set the established coding agents converged on: `run_command`, `read_file`,
  `write_file`, `edit_file`, `list_directory`, `find_files`, `search_text`, plus `finish`
- **Manual and Auto approval.** Manual stops before every command and every file change and
  shows an approval bar above the composer with Approve, Always allow this, and Deny. "Always
  allow this" remembers that command for the session, matched on its leading tokens so
  approving `git status` never quietly approves `git push --force`. Auto runs without stopping
- **Scope control.** The agent is confined to a folder you choose, or released to the entire
  computer. Both the whole-computer scope and Auto approval require an explicit confirmation
- Works on Local, Hybrid Local, and Cloud, and across model sizes. Capable models get JSON tool
  calls and up to 24 steps; sub-4B models get a flat `TOOL name` + `key: value` protocol they can
  actually produce, a smaller step budget, and trimmed tool output so results do not swamp their
  context
- **Running-step indicator.** A quiet one-line note above the composer names the step in flight
  ("Ran dotnet build", "Read App.xaml", "Waiting for approval") and disappears when the run ends

### Changed
- The Single Model toggle is now a full-width control that names the active mode with a role
  count, instead of a small chip that dimmed itself to 72% opacity and read as disabled

### Safety
- A short list of whole-machine operations is refused in both Manual and Auto: formatting a
  drive, creating a filesystem, repartitioning, deleting a drive root or the filesystem root,
  rewriting the boot configuration, wiping free space, shutting the machine down, and fork
  bombs. Writes into `Windows\System32` and `SysWOW64` are refused as well
- The block list is matched narrowly so ordinary work is untouched: `rm -rf ./build`,
  `del /q obj\temp.txt`, `git reset --hard`, and `npm run format` all run normally

## [V1.9.2] - 2026-09-18

### Added
- **Durable Project Knowledge Base.** Workplace can retain any number of files or an entire
  folder with the current project. Files are copied into project-owned storage, restored after
  restart, and can be managed or removed individually from the Project Knowledge Base screen.
- **Hybrid project retrieval.** Project Knowledge uses lexical, BM25, optional local semantic,
  reciprocal-rank fusion, and diversity ranking to supply cited passages within each model's
  context budget across local, hybrid, and cloud execution.

### Changed
- **OTA release versioning.** The running app version, GitHub release tag, package name, and
  in-app update notification now align on `v1.9.2` through the release pipeline's single
  `.csproj` version source.
- Removed the separate Council Session Memory / Study Session feature; Project Knowledge is now
  the durable project-scoped reference system.

## [V1.9.1] - 2026-09-14

Computer Use, app theming, attachment previews, and Skills that produce real deliverables.

### Added
- **Computer Use.** Type `@ComputerUse` with a goal in the Workplace composer and Axiom
  drives the desktop: screen capture, planning, mouse and keyboard input, and verification
  that each action actually landed. Runs in a dedicated session window with a pointer
  overlay and an action log, with safety checks on navigation and target selection.
  Requires a vision-capable model; Axiom probes the active model first and explains why a
  run cannot start instead of failing partway through
- **App themes.** Settings -> General switches the whole application between Axiom Dark
  and Gruvbox Dark. The change applies instantly with no restart and is remembered across
  sessions. Covers both chats, dialogs, the Effort picker, rendered chat bubbles, and the
  native Windows title bar
- **Attachment previews.** Uploaded files and images now show a thumbnail chip above the
  composer in both Normal Chat and Workplace, so you can see what you attached before
  sending
- **Positional attachment references.** "In the 3rd attached image" or "the first PDF" now
  resolves to the right attachment, on every model size and inference mode
- **Skills deliver rendered artifacts.** Slide Deck Studio, PDF Studio, and Data Analysis
  now produce a real deck, print-ready document, or charted report in the Project Canvas;
  Document Summarizer and Code Review answer in chat. Each Skill carries an explicit
  purpose and explicit limits
- Skills route to the Project Canvas automatically when an attached rendering Skill matches
  the request, with no `@ProjectCanvas` needed. Deliverable terms are narrower than
  activation terms, so a one-number question still gets a one-number answer
- Skills work below 4B parameters: a model too small to author correct HTML supplies a
  short structured outline instead and Axiom composes the artifact itself. The authoring
  contract is sized from the model's measured parameter count (sub-1B / 1-4B / 4B+), and
  cloud and unmeasured models get the full contract
- A Skills button in the Workplace composer. Attachments stay global across both chats,
  and the Builder receives the canvas contract at its own model tier
- Custom Skills can declare a rendered deliverable rather than only a chat answer
- Effort control for reasoning, generation, and tool budgets

### Fixed
- Hybrid Local endpoints that stream newline-delimited JSON (Ollama-compatible servers)
  returned "The model did not produce a response for this input." The stream parser only
  understood SSE `data:` framing and silently discarded every NDJSON chunk
- Reasoning models that emit `reasoning_content` or `thinking` instead of `reasoning` now
  stream correctly, and a `message` payload is accepted where `delta` is expected

### Changed
- Normal Chat: removed the sidebar-collapse control and the Recents header, replaced the
  right-edge Project Canvas rail with a toggle in the tab bar, and modernised the Web,
  Stop, and Send buttons
- Workplace: removed the stage bar, moved the context meters into the header, flattened the
  composer into a single card with more room for the prompt, and added a Workplace-only
  control to collapse the chat pane

## [V1.8.6] - 2026-08-14

Updater orphaned-instance fix -- the actual root cause.

### Fixed
- Found the real cause behind every update failure this cycle, including the ones the
  V1.8.4/V1.8.5 hotfixes narrowed but didn't fully close: a failed update automatically
  relaunches the installed copy (`TryRestartInstalledCopy`), and that relaunch always goes
  through the normal single-instance check. If another copy from an earlier failed
  attempt was still silently running -- its own "Axiom is already running" dialog never
  seen or dismissed -- the new relaunch hit that same dialog and became one more orphan
  itself, invisible and still holding the installed DLLs open. Each subsequent failed
  update compounded this; eleven separate Axiom processes had accumulated behind the
  scenes, several matching PIDs already logged as "did not exit" hours earlier
- The updater's post-update relaunch is now tagged as a silent restart; if it finds Axiom
  already running, it exits quietly instead of showing a dialog nobody may ever see or
  dismiss
- Before every update, the updater now sweeps for and terminates *any* process actually
  running the installed executable, not only the one process ID it was launched to wait
  for -- so a backlog of orphans from before this fix can't keep blocking future updates
  either

## [V1.8.5] - 2026-08-14

Updater file-swap reliability hotfix, part 3.

### Fixed
- Fixed the in-app updater still failing after the V1.8.4 hotfix, this time with:
  `Could not replace "...\Accessibility.dll.axiom-update-old" after retrying for 21s --
  another process kept it open the whole time.` A stock, unchanged-release-over-release
  WPF/.NET redistributable was held open continuously by an external process (most likely
  Windows Defender real-time scanning) for longer than any bounded retry should reasonably
  wait
- Root fix, not a longer timeout: the updater now compares each file's content to what's
  already installed before touching it at all, and skips the replace entirely when they
  already match byte-for-byte. Most files in a self-contained build (the .NET runtime,
  WPF, WindowsAppSDK, the CUDA backend, ...) are identical release over release -- only
  Axiom's own changed assemblies still go through the replace/retry path. This removes
  the entire class of "an external process has this exact unchanged file open" failures
  and makes ordinary updates noticeably faster besides
- update.log now records how many files were replaced vs. already up to date for each
  applied update

## [V1.8.4] - 2026-08-14

Updater file-swap reliability hotfix, part 2.

### Fixed
- Fixed the in-app updater still failing with "Access to the path is denied" on some
  machines after the V1.8.3 hotfix, because the previous retry budget (~3 seconds) was too
  short: update.log showed the file lock clearing in under a second on one machine and
  still being held 20+ seconds after the forced process kill on another
- Widened the file-swap retry to a 20-second wall-clock budget with capped exponential
  backoff, comfortably covering the slower observed case
- The error now names the exact file that stayed locked (previously the underlying
  .NET exception carried no path, making a real, non-transient lock impossible to
  diagnose from the log alone)

## [V1.8.3] - 2026-08-14

Updater file-swap reliability hotfix.

### Fixed
- Fixed the in-app updater intermittently failing with "Access to the path is denied" right
  after force-closing a slow-to-exit Axiom process, leaving the update cancelled and the
  previous version safely reinstalled but not applied
- Root cause: Windows can keep a just-terminated process's loaded EXE/DLL briefly locked (or
  a real-time antivirus scanner can grab the file the instant it's released) even after the
  updater already confirmed the process handle itself had exited, so the very next file
  rename could hit a transient sharing violation unrelated to real permissions
- The updater now retries the file swap with a short bounded backoff (up to ~3 seconds
  total) before treating a locked file as a genuine failure, so a brief post-kill lock no
  longer aborts the update; a truly stuck file still fails loudly and rolls back safely as
  before

## [V1.8.2] - 2026-08-14

Project Canvas thinking hotfix.

### Fixed
- Fixed `@ProjectCanvas` in Normal Chat appearing to hang on "Thinking" forever with no
  output, across Local, Hybrid Local, and Cloud modes
- Root cause: the `@ProjectCanvas` instruction reads as a demanding one-shot authoring
  task, which regularly pushed the automatic thinking gate (Local) or the reasoning
  request (Cloud/Hybrid via OpenRouter) on for these prompts. With thinking on, the chat
  bubble intentionally withholds every UI update until generation fully finishes, and a
  model can spend its entire completion budget drafting the artifact inside its hidden
  reasoning channel and never reach a visible answer -- reproducing as a static
  "Thinking" indicator that renders nothing once generation stops
- `@ProjectCanvas` requests now skip the reasoning pass in both pipelines so generation
  streams live and the model writes the artifact directly instead of drafting it in a
  hidden channel first
- Reinforced the `@ProjectCanvas` system instruction to tell the model to skip silent
  deliberation and answer directly, as a second layer of defense for models that reason
  internally regardless of this setting

## [V1.8.1] - 2026-08-14

Seamless updater shutdown hotfix.

### Fixed
- Fixed in-app updates stopping after staging because the original Axiom process could
  remain alive indefinitely during shutdown
- Added a bounded pre-update state save and shutdown watchdog so future updates close
  cleanly even when a background component does not terminate normally
- Made the staged helper verify the exact installed executable, process ID, and start
  time before terminating a stalled old process and continuing the requested update
- Removed completed download and staging folders after a successful update while
  preserving chats, settings, models, connectors, and other user data
- Kept package replacement transactional: old managed files and temporary backups are
  removed only after every v1.8.1 file has been staged successfully, then Axiom restarts
  from the updated installation automatically

## [V1.8.0] - 2026-08-14

Normal Chat Project Canvas release.

### Added
- Added `@ProjectCanvas` to Normal Chat's `@` menu for Local, Hybrid Local, and
  OpenRouter Cloud modes, with gold mention highlighting in the composer
- Added a responsive right-side Project Canvas with an adaptive collapsed handle,
  smooth open/close animation, automatic expansion after artifact completion,
  Preview and Source modes, source copy, and file export
- Reused Workplace artifact detection so Normal Chat can render self-contained HTML,
  SVG, interactive JavaScript, and formatted Markdown documents offline
- Made calculator and Python tools available when a Project Canvas request benefits
  from them, and added bounded Java compile/run support for explicit Java tasks

### Fixed
- Prevented rendered LaTeX, Markdown tables, and other rich messages from flashing
  back to raw source while scrolling by restoring recycled rows from a bounded
  rendered-image cache
- Cleared the Normal Chat canvas when starting or switching chats so artifacts do not
  leak between conversations

## [V1.7.2] - 2026-08-13

Updater reliability hotfix.

### Fixed
- Closed the downloaded update file before checksum verification, preventing the
  updater from locking its own completed `.partial` ZIP and reporting a failed download
- Added regression coverage that opens the completed download exclusively for verification
- Fixed clean-checkout release automation by restoring test dependencies before packaging

### Updating
- V1.7.0 and V1.7.1 users must install V1.7.2 manually once because the affected
  updater cannot install its own repair; in-app updates work normally from V1.7.2 onward

## [V1.7.1] - 2026-08-13

Cloud reliability patch.

### Added
- Added a one-command GitHub release workflow that tests, packages, generates
  changelog-based release notes, creates the version tag/release, and uploads the ZIP
- Added configurable updater storage through `AXIOM_UPDATE_DIR`; this development
  computer uses `E:\Axiom-Updates` for release packages, downloads, and staging
- Added a concise release-note summary to the in-app update notification
- Removed unused Linux native binaries from the Windows release package and replaced
  the unreliable PowerShell archive step with direct validated ZIP creation

### Fixed
- Removed the blocking Workplace cloud activation probe that could remain on
  `Validating` after a provider accepted the request but never returned a body
- Added bounded first-stream and first-content deadlines so stalled OpenRouter
  providers automatically move through Axiom's fallback chain instead of leaving
  Normal Chat on `Thinking`
- Reduced idle and total stream ceilings while retaining enough time for long,
  actively streaming coding responses
- Fixed streamed answer text being duplicated into the hidden reasoning channel
- Added regression coverage for plain and structured OpenRouter content separation

## [V1.7.0] - 2026-08-13

Agent modes, reusable capabilities, desktop integration, and in-app delivery release.

### Workplace
- Added Single Model mode: one agent plans, uses tools, executes, and verifies without
  Architect, Builder, or Critic role handoffs
- Added a Workplace header toggle for switching between Council and Single Model modes
- Preserved tools, Project Canvas, codebase access, attachments, context controls, session
  memory, persistence, and cloud/local execution across both modes

### Skills and Plugins
- Replaced the Normal Chat Templates and System buttons with Skills and Plugins panels
- Added five global built-in Skills: PDF Studio, Slide Deck Studio, Document Summarizer,
  Data Analysis, and Code Review
- Added user-created instruction Skills with locally persisted attachment state
- Added Web Research, Data Lab, File Intelligence, Connected Apps, and Creator Studio Plugins
- Attached capabilities apply across Local, Cloud, Hybrid Local, Council, and Single Model modes

### Models
- Renamed Edios 1 to Edios 1.5 and moved it to Google Gemma 4 31B (free)
- Renamed Hepha 1 to Hepha 2.5 Coder and moved it to NVIDIA Nemotron 3 Ultra (free)
- Added model-specific prompting and tool behavior for the new cloud profiles

### Desktop and updates
- Added explicit background-operation and system-tray controls in Settings
- Hidden tray mode suspends UI activity and releases heavy local model caches after active work
- Replaced application, taskbar, and Normal Chat branding with the Axiom logo
- Added stable GitHub Release checks, in-app update notifications, verified ZIP downloads,
  safe staged replacement, automatic restart, and protected local user data
- Added clean release packaging scripts, update manifests, release documentation, and tests

## [V1.6] - 2026-8-11

Workflow, focus, and polish release: the council keeps one model for the whole task, the app
tells you when your API key runs out, and the workplace chat got a visual overhaul — plus a
second improvement batch: first-run model downloader, chat search/pin/rename, native markdown
council cards, Builder vision, diff-aware Critic reviews, exact cloud token accounting,
hardened offline canvas, completion toasts, a Settings log viewer, and a unit test suite.

### Cloud & council behavior
- The Workplace Council no longer falls back to a different cloud model mid-task — a silent
  model swap left the replacement model unable to continue what the first model started. The
  council now stays on its selected model, recovering with a bounded same-model retry instead
- New API-key exhaustion detection: when the OpenRouter key is out of credits (402) or past its
  free daily quota, both Normal Chat and the Workplace show a clear notification instead of a
  generic provider error
- Every AI model in the app (cloud and local, chat and council) now runs on a permanent hidden
  truth-first foundation layer beneath all feature prompts

### Settings
- The API usage display under the OpenRouter key is now a pill-shaped meter showing used,
  limit, and remaining requests, with a low-quota/exhausted warning line

### Workplace chat UI/UX
- Header status items are now clean chips instead of one dot-separated line
- Chat cards were redesigned: real separation between turns, breathing room, a slim rounded
  role-accent rail, warmer card tints that match the app theme, and better line spacing
- The Agentic Pause banner uses the app's gold accent instead of error-red

### Performance
- Live streaming previews (council and cloud chat) are throttled to UI-rate updates instead of
  re-rendering the full text on every token — long deliverables no longer saturate the UI thread
- Workplace card brushes are shared and frozen; formatted card text is cached per change
- Session memory (Hippocampus) caches keyword sets; queries, consolidation, and dedup no longer
  re-run regex extraction per entry
- PDF text extraction line grouping is linear instead of quadratic on dense pages

### Features
- Web search: sub-queries now run concurrently, tracking parameters are stripped so duplicate
  articles dedup correctly, and stable docs/reference lookups are cached longer
- Study Session: one failed chunk no longer aborts the whole run — it is skipped and logged
- Council session-memory tool results now include their source/tag labels so models can weigh
  studied references against prior role outputs

---

## [V1.5] — 2026-07-08

Reliability and intelligence release: cloud chat can no longer hang, local models of every size
use tools safely, and the Codebase Access pipeline verifies that patches actually implement the
request.

### Cloud reliability
- Fixed the endless-loading hang in cloud Normal Chat: streamed responses now have idle/total
  deadlines, mid-stream provider errors are detected, and all failure shapes automatically fall
  back to the next cloud model — partial answers are kept instead of discarded
- All response reads are time-bounded; stalled providers can no longer freeze a turn

### Local model intelligence & tools
- Local models are now profiled into size classes (<1B / 1–4B / 4–10B / 10B+) and the pipeline
  scales tool routing, context budgets, and prompts to what each class can actually handle
- New deterministic tool intent router: calculations, unit conversions, current-info lookups,
  file reads, codebase searches, and session-memory recalls are detected from the request itself
  — hallucination-free, for every model size
- Tool calls are semantically validated (invented numbers, unknown file paths, and off-topic
  queries are rejected with a targeted correction), and tool results are digested into plain
  facts for small models so they use them instead of echoing them
- Mid-generation [PAUSE:] tool calls tolerate the syntax drift small models produce, and pause
  budgets scale with model size
- New per-model tool reliability ledger: models that route tools well earn extra calls; models
  that misroute are stepped down automatically
- Sub-1B models no longer hallucinate tool output (the "PYTHON_MATH / execution output" failure)

### Council / Codebase Access
- Patches are now checked for requirement relevance: a patch that modifies unrelated code
  instead of implementing the request is rejected and retried with a targeted correction
- Applying a patch no longer leaves ".bak" files in the connected workspace, and stale ones are
  cleaned up
- The post-apply Git report now separates pre-existing working-tree changes from changes made by
  the patch

### Production hardening
- Single-instance guard: a second Axiom instance can no longer silently corrupt chats/settings
- Crash dialogs are now user-friendly and point to the diagnostic log; full stack traces go to
  the log file, and background task failures are always recorded
- Diagnostic logs are size-capped with rotation instead of growing forever
- PDF validation no longer misreads short files; removed the deprecated System.Data.SqlClient
  dependency and dead code

---

## [V1.2] — 2026-06-05

First official release of Axiom — a major overhaul.

- Major improvements to the council backend/pipeline and role fixes
- Web search fixes and improvements
- New cloud models
- GPU usage improvement (Nvidia)
- Context improvements
- New feature: Artifact Rendering
- Qwen3-Coder-480B-A35B-Instruct added as the council AI model in Workplace Council Mode

---

## [v0.01] — 2026-05-06 (Pre-release)

Initial pre-release of Axiom. Released to gather reviews, suggestions, and real-world usage feedback.

> This is a pre-release. Bugs and unexpected behavior may occur.
