# Changelog

All notable changes to DefenseClaw for Windows (community) are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

To cut a release: move what is under `[Unreleased]` into a new `## [X.Y.Z]` section, then push the tag `vX.Y.Z`. The release
workflow uses that section as the release's Highlights and fails when it is empty (it falls back to the tag's annotated message).

## [Unreleased]

### Added
- Feature parity with the Mac companion app (keitheobrien/defenseclaw_mac 1.1.26) and with the DefenseClaw 0.8.10 terminal UI:
  the same panels, setup flows, policy and inventory views, and runtime views, with every state-changing action reviewed and
  shown in the Activity panel before it runs.
- Support for DefenseClaw 1.0: the app detects which runtime is installed and only offers the features that runtime has.
  It covers the 1.0 releases 1.0.0 to 1.0.14; a feature added by a later release is offered only when the installed runtime has it.
- DefenseClaw 1.0.7: the Decision model card (`setup decision-model`, including which connectors it answers alone); an Overview row
  when the audit store is over its size cap; a "not enforced" row for a connector the gateway did not start, with reviewed Remove and
  Restart; hook refusals during a gateway outage labelled in Logs and Audit; JUDGE-UNAVAILABLE-ESCALATED labelled wherever its rule id appears; the per-user
  launcher's own failure reason in Settings, Updates and About; Updates warnings for a linked data folder.
- DefenseClaw 1.0.8: Claude Cowork protection (an Overview row, a Setup wizard that builds the plugin and shows the upload steps in
  Claude Desktop, a readiness row, and the uninstall and reset warnings); Claude Desktop in AI Discovery; Cowork rows marked in Logs,
  Audit and Alerts; `openai-compatible` and `custom-openai` providers and `guardrail.judge.extra_body` in the config editor; OpenCode
  shown as supported; an Overview row for agent hooks still on the old PowerShell bridge; OTLP counters scope and replay on the
  Observability card; the upgrade-path warning and the config.yaml settings a rollback leaves behind.
- DefenseClaw 1.0.9: a stuck pending connector write offers "Finish the interrupted change" on Overview (`defenseclaw-gateway connector recover-config`,
  reviewed) in place of moving the files aside, and the upgrade hint and pre-flight say the same; 1.0.8 and older are unchanged, and with the 1.0.9
  installer over an older runtime the card says that command needs 1.0.9. If the command cannot finish a change, the text says the recovery files stay in the
  data folder and the upgrade stays refused; the copyable command pastes in PowerShell and Command Prompt. The installer's "uv cache folder is N characters
  long" stop shows as a refusal with nothing changed and the app's fix (not the installer's terminal-only one), and a pre-flight "uv cache path" row warns first (Warn, not Block) and says to restart the app after setting `UV_CACHE_DIR`.
  The 0.8.x Setup leftover row explains what 1.0.9 `defenseclaw uninstall` and `init` do with a Setup install kept beside 1.0. Overview shows when the watcher
  turns admission scanning off for linked skill or plugin folders; the gateway's repair for a connector it did not start (copy only, never run); a hook launcher
  or guard that differs from the installer's recorded copy or has no record (from a recent doctor run); and that the host sensor's dropped-events count stays
  until the gateway restarts. The judge `max_parallel` hint is dropped for a local judge when the key is unset.
- DefenseClaw 1.0.9, Cowork: a plugin built by an older release (`cowork_plugin_stale`) is flagged on Overview ("Rebuild the Cowork plugin", also the AI Discovery button's text then), in Setup readiness
  and in the Cowork wizard, which leads to building it again and uploading the new zip. Removing the Claude Code connector (any of its names) warns in the review
  that Cowork stops being protected (1.0.8 and 1.0.9 each in their own words). The Cowork removal sentence follows the installed runtime in the uninstall and reset review, the Updates card's rollback
  note and the Add/Remove Programs leftover row (on 1.0.9 a plugin built by it lets calls run after the data folder is removed; older plugins may block them).
- DefenseClaw 1.0.9, rules: on 1.0.9, Alerts, Logs and Audit add a plain-words line beside the runtime's own rule title for `ACTION-OPERAND-BOUND`, `ACTION-SHARE-BODY-UNREAD`, `TOOL-PATH-UNVERIFIED`,
  `tamper.agent_hook_config_disable` and `tamper.agent_hook_config_write`, and an `ACTION-COMPOUND-LIMIT` row says whether the call ran or was blocked. Alerts mark
  Cowork calls listed only by the runtime. The protected-files card states 1.0.9's shell-write floor and self-protection. Rule-pack levels follow
  `defenseclaw-pack.json` when present (read once per Policy refresh, its key matched as the gateway matches it), else the folder name.
- DefenseClaw 1.0.10, connectors: `setup -c`, `--detected` and `--all` add or update the connectors they name and keep every other one. On 1.0.10 the batch dialog
  starts configured connectors unticked and names only the ticked ones (`--connector` each; it does not offer `--detected` or `--all` there, which would give every connector they name,
  configured ones included, the chosen mode). A ticked configured connector reads "Set up X again (stays MODE)" at its own mode, a connector with no mode of its own shows the global
  `guardrail.mode`, the others are "Left as they were" in place of "will be dropped", and the dialog points to "Remove a connector…" for stopping one. Connector names from config.yaml
  are shown escaped and cut to 64 characters. A roster that is empty or holds OpenClaw or ZeptoClaw, and 1.0.9 and older, read as before.
- DefenseClaw 1.0.10, OpenClaw on native Windows (before 1.0.10 the CLI calls it unsupported there): the Setup OpenClaw card opens on what has to be in place, in the
  runtime's words (OpenClaw 2026.8.35 or later, `init --connector openclaw` on a new install, OpenClaw's own gateway running, the preflight command as text to copy,
  OpenClaw's gateway restarting after setup); the card follows a runtime probe that lands after it was loaded. OpenClaw runs alone: `setup openclaw` refuses while a hook
  connector is configured and `--replace` removes them all, so its review warns of that, is tiered Destructive on every review path (the wizard, Overview and the Activity rerun; the palette does not pass `--replace` on) and in any option order, and carries the "Cowork stops being protected" bar when Cowork was set up.
  The Gateway card, the config editor's connector pickers and the hook fail-mode rule text no longer call OpenClaw unsupported or proxy-based on Windows.
- DefenseClaw 1.0.10, Overview: a row for an agent that updated itself in place (Codex, Amp, Hermes, OpenCode; the gateway keeps running and does not start it: with several connectors it lists it as not started, with one it reports the guardrail in error), with the reviewed
  "Re-select Codex" for Codex and copy-only `defenseclaw setup <name> --yes` for the others (Critical when no other connector is enforced, else High); a High row when the configured OpenClaw plugin
  has not called in (not drawn for an OpenClaw the gateway did not start); an Info row when OpenClaw is found but not set up; the outcomes of a connector's hook when the gateway is down, does not
  answer or the hook errors (`status --json` `on_failure`); "Model routing" and "Tokenomics" rows on the Configuration card (state only; usage is the last 24 hours from `GET /usage`, and only when
  config.yaml turns tokenomics and its local store on); a Cascade row on the Effective policy card, and warnings when the gateway reports an invalid cascade (High when it says the fallback is weaker) or refuses a reload because of it. The tokenomics figure says when it was read if the gateway stops answering, and its read no longer delays the status read. The Overview blocks count leaves out shadow measurement rows. A malformed `openclaw_plugin` in `/health` is ignored instead of failing the health read.
- DefenseClaw 1.0.10, credentials: the gateway-token lookup skips `OPENCLAW_GATEWAY_TOKEN` and any value equal to it, as the gateway does, and no longer counts it as DefenseClaw's own token.
- DefenseClaw 1.0.10, commands: the palette uses the 1.0.10 command list (281 entries: 239 offered, 19 hidden by the runtime, 23 left out by the app: the 8 `substrate` commands and the 15 `routing`
  commands that change settings). `setup openclaw` is offered; the read-only `routing` commands (`status`, `models list`, `rules list`, `budgets list`, `pricing show`, `explain`, `usage`) and
  `routing test` are added, each reviewed first with a sentence saying what it does. The older command lists are unchanged. On 1.0.10 only nine `routing` settings ask for a gateway restart,
  and `routing test` is copy only; its sentence says the configured classifier receives the prompt. The Agents panel's Tokens and Cost tiles say where model usage is recorded. `tools/gen-tui-registry.py` takes an optional fourth `--routing` source.
- DefenseClaw 1.0.10, guardrail: Audit and Logs label the default-on shadow measurement rows (no action taken, left out of "Actionable only"), inspection timeouts (a scan timeout is actionable)
  and the cascade's "not applied as written" row; a hook refusal logged to `hook-failures.dropped` is labelled as a hook refusal, not a policy block. Alerts, Logs and Audit explain
  `ALIGNMENT-DRIFT` (saying when it only measured; a row the lane let through as an alert reads the same in every panel) and word `ACTION-COMPOUND-LIMIT` for commands, tool output and model replies; `ACTION-OPERAND-BOUND` keeps its label for old rows.
  Policies has a read-only Cascade block with an on-demand Explain (`defenseclaw guardrail cascade explain`), a severity-matrix caveat when a cascade is set, and CRITICAL shown at least
  at `admin.critical_floor`. The Decision model card offers the protocol (System One or Gemini Decision 1), no longer offers `--on-confident-block` on 1.0.10, and warns that a rollback needs
  `decision_model.protocol` removed, also when the CLI writes it from a Google endpoint URL; its "needs a URL and a model" bar counts what config.yaml already holds.
- DefenseClaw 1.0.10, rollback and upgrade: the rollback note and review warning "Settings made since the upgrade" name the settings the older release does not accept from a table of 67 keys
  (at most ten named, then a count; see [docs/UPDATING.md](docs/UPDATING.md)). When routing is on with Claude Code or Codex route-only and the older release has no route-only, the review says the installer
  puts their model settings back and those agents need a restart, and the result shows the installer's warning if it could not. When install.ps1 1.0.10 stops because Python packages still differ
  from their wheels after a fresh download, the card says nothing was changed and names the uv cache folder to delete before upgrading again. Both installer messages are recognised when the console wrapped them.
- DefenseClaw 1.0.11, routing: a read-only Model Routing page in System, on runtimes 1.0.10 and later, with Routing, Usage and Prices tabs. Routing shows status, route-only
  connectors, models, rules, budgets and recent decisions. Usage groups the model usage by day, week or month, and by model, connector, route, user, group or profile
  (`GET /usage` only). Prices lists the price table. When routing is off it says so and shows the setup command as copy-only text. A read that gives no answer in 30 s shows
  "Routing status could not be read." in neutral text. Setup > Routing on 1.0.11 says that only the vllm_sr classifier is refused on Windows and names
  `defenseclaw routing setup --classifier rules`. On 1.0.11, changing only `routing.enabled` no longer asks for a gateway restart when the classifier is rules or systemone.
- DefenseClaw 1.0.11, inventory records: Audit and Logs label them as their own type and keep them out of "Actionable only" and the unread counts. Inventory diagnostics
  are hidden by default behind an "Inventory diagnostics" switch (shown on 1.0.11 only); a search or filter that names `local_inventory_diagnostic` shows them while it is off.
  The Overview 24-hour severity tiles and total leave them out. An unread count whose look-ahead ends inside inventory records shows the full badge, not too few. On 1.0.10 and
  older the Audit, Logs, unread and Overview statements are unchanged. AI Discovery: a skill's detail shows its scope, home-relative location, version, author, plugin and content-hash status.
- DefenseClaw 1.0.11, policy and config: the Policies cascade line says the effects lane is on by default (1.0.10 reads as before, also for an explicit `lanes.effects`).
  Rollback advice knows the 25 config keys added at 1.0.11 and the note names at most 3 keys; the config editor has hints for the three 1.0.11 keys. The Overview doctor card
  shows the doctor's next step under warn and fail checks as copy-only text. Plain labels for `TRIAGE-EVALUATION-FAULT`, `ACTION-ARTIFACT-UNREAD` and `TOOLRESULT-TASK-DIRECTIVE`.
- DefenseClaw 1.0.12: recognised. OpenCode V2 install advice is `npm install -g @opencode/cli@2.2` (the older `@2` could install a 2.3, which no release accepts);
  the upgrade card still recognises an older installer's `@2` line. Saving `fleet.auto_register` or `fleet.verdict_cache_size` asks for a gateway restart on 1.0.12.
  Rollback advice knows the 1.0.12 config keys and `routing.admin.budgets[].warn_at_percent`. Plain labels for `ACTION-UNCERTAIN-EFFECT` and the five Windows
  technique rules; `ACTION-ARTIFACT-UNREAD` also covers a script too long to check fully. The Hermes setup card does not offer `--profile`, which Windows refuses.
- DefenseClaw 1.0.13: recognised. Runtime Sensors offers the Plane D runtime visibility choice (`--enable-runtime-visibility` / `--no-enable-runtime-visibility`)
  when connected to 1.0.13+, and the Runtime monitoring card renders Plane D when selected or reported by the gateway. The config editor adds hints for
  the 1.0.13 keys (`guardrail.profile_selection`, `guardrail.profiles.*.priority`, `guardrail.profiles.*.machine_overlay`,
  `ai_discovery.runtime.enable_file_drop_detection`, `ai_discovery.runtime.file_drop_roots`, `guardrail.detection_strategy_tool_result`,
  `guardrail.semantic_tool_result_threshold`) and updates its profile-assignments note when `guardrail.profile_selection` is `priority`. Rollback advice
  knows the eight 1.0.13 config keys and Plane D (`ai_discovery.runtime.planes`).
- DefenseClaw 1.0.14: recognised. Emergency Stop (Preview) can be started, watched and released from the app: "Emergency Stop…" in Overview's Quick Actions and
  in the command palette opens a dialog with the active stops, a Release button for each, and a form for a new one (what it does, every agent or chosen
  ones, how long, why). Each change shows the exact command and waits for confirmation; freezing or ending agent programs also needs a tick. While a stop
  is active, or its saved state is damaged, Overview says so in the first row of "What needs attention", also when the gateway is down. Alerts lists
  each stop that started, ran out, was refused or enforced, and its release, in plain words. The config editor has hints for the `emergency_stop` keys, and
  rollback advice covers them.
- Overview and tray, runtimes 1.0.10 and later: Hook Calls counts the allows the runtime keeps only as a `hook_decision` row. Each call counts once and totals on
  older runtimes are unchanged. The number shows "+" while rows are still being counted or the count is not exact.
- Layout follows the Mac app 1.1.40. The sidebar has Overview above four groups: Monitor (Alerts, Logs, Audit), Protect (Policies, Sandboxes, Skills,
  MCP Servers, Plugins, Tools), Discover (Inventory, AI Discovery, Runtime Sensors, Registries, Agents) and System (Setup, Model Routing, Agent Substrate, Activity),
  with Settings in the footer. One list (`Services/PanelCatalog.cs`) feeds the sidebar, the Go menu and the command palette. Panel ids and pinned shortcuts are unchanged.
- Menu bar: File, View, Go, Gateway, Actions and Help. Gateway has Start, Restart and Stop, which open the same review as the palette, and Gateway settings. Actions replaces the old Monitor and Commands menus.
- Agent Substrate page in System, on runtimes 1.0.10 and later: what Substrate needs and copy-only terminal commands. The app contacts no cluster and the Substrate commands
  stay out of the palette.
- AI Discovery: a read-only Skills view. A runtime 1.0.11 reports the skill inventory; an older runtime is told it reports no skill metadata.
- Overview follows the Mac order: status, attention, Enforcement (four tiles in a row), Connectors, Services beside Scanners, Quick Actions, then the sections
  Activity, Health checks and discovered agents, Configuration and Observability. A section folds and remembers its state (`disclosure` in settings.json); a closed
  section shows its warning count, and an urgent notice is never folded away.
- Setup has the headings Essentials, Protection and Integrations, then a Policy and Runtime section (Model Routing and Budgets & Usage open Model Routing, Guardrail
  Cascade & Runtime Controls opens Policies, Agent Substrate opens Agent Substrate, Redaction Policy opens the redaction window). It only opens existing pages. The config
  editor sits under a divider and the Windows-only tiles are below it.
- Audit shows `payload_json` in the inspector for native rows of runtime 1.0.4 and later, in place of "(no structured payload)". It is read for the selected row only,
  masked, and named by its column. Alerts built from audit findings and Activity Mutations read the same payload and mask credentials in it.
- In-app upgrade to DefenseClaw 1.0, with an install-state panel showing what was changed and how to roll back.
- Runtime monitoring: gateway, audit and alert status kept current, with start-gateway buttons where the gateway is down.
- Administrator mode: an optional, separately confirmed helper (`DefenseClaw.GatewayAdmin.exe`) that starts, stops and restarts
  the gateway elevated, after showing its SHA-256 and asking Windows for one prompt.
- Restart the app from the post-upgrade bar and from the tray.
- Installer (`DefenseClawWin-X.Y.Z-Setup-x64.exe`, per user, no administrator rights), portable zip, `install.ps1` one-line
  installer, `checksums.txt`, and GitHub build-provenance attestations for every release asset.

### Changed
- Shorter, plainer text on every page. Row details, card intros, help, tooltips, wizard steps and review warnings say the state, then the
  action. Each warning, command, flag, path and version is kept. Text the runtime supplies is not reworded. Long log messages and skill
  descriptions are clipped to two lines, and the full text is in the detail pane and the tooltip.
- One word for each thing across pages: "Activity", "this machine", "fail mode", "Setup installer". Text names the button to use
  ("select Refresh"), and every reviewed action says "Nothing runs until you confirm."
- Facts that were only in a tooltip are now on screen. On Overview, a fail mode row has an "Outage behaviour" expander with one case per
  line, attention rows have an expander for the outage rule, and a protected-file change says "Attribution is by time." The Hook fail mode
  row reads "not saved, policy tier decides" where that rule applies. The Settings auto-start row lists when the gateway is not started.
- First run: the "policy" fail mode choice now says it keeps a mode saved earlier, and that other hook failures always block.
- Pages load faster: Overview, Model Routing, AI Runtime Sensors, Policies, Inventory and Setup run their reads side by side, and audit totals
  that have not changed are not read again.
- Long lists update in one step instead of row by row, and Logs no longer updates the screen while it is hidden.
- Startup does less: the update and start-at-sign-in checks run in the background, log files open only when Logs does, and window icons are
  kept between launches.
- The app is set to use less memory, and the download leaves out languages it does not use.
- Smaller programs: the app is about 148 MB instead of 184 MB, and the administrator helper about 4 MB instead of 71 MB. The app leaves out parts
  of the Microsoft runtime nothing in it uses. The helper is now native code, needs no .NET runtime of its own and starts about ten times faster.
  An older helper already installed in Program Files is updated by the next start or restart as administrator; see below.
- Startup asks an unchanged DefenseClaw what it supports once, not at every launch: two short commands run at sign-in instead of up to ten.
  A repaired, reinstalled or broken DefenseClaw is noticed and asked everything again, and so does Refresh.
- Administrator mode: a newer administrator helper now replaces the older one in Program Files. Start, Restart and Repair ownership as administrator
  do it first, and Prepare administrator copy does it by itself. Windows asks first. Stop does not wait for it, and the app never replaces a newer
  helper with an older one (CUST-542).
- The once-a-minute count of detection-only findings no longer reads every event of the last day.
- Background alert checks are no longer listed in Activity. Commands you run and page reads still are.
- Administrator mode: Stop goes straight to the administrator stop when the running gateway is the app's administrator copy, and the window
  shows progress while the gateway starts, stops or restarts.

### Fixed
- Tray menu: the first right-click opens on the monitor you clicked, not another one.
- Gateway start, stop and restart are labelled "as Administrator" in the tray, the Gateway menu, the command palette and Overview Diagnostics
  while administrator mode is active.
- Installer: `install.ps1 -Version` warns when GitHub's API cannot be reached, because it then cannot tell whether that version is a draft or
  a pre-release.
- Runtime update check: when GitHub's API refuses or does not answer (its anonymous rate limit is shared per IP address), the app reads the latest release from the repository's release page instead, accepting only a redirect to this repository's own tag with a valid version; the installer's checksum and signature checks are unchanged.
- A failed update check is no longer shown as "Up to date": Settings, the Updates window, the banner and the app's own update row say "Could not check" with the reason and the age of the last good check.
- With the gateway stopped: Settings shows the installed runtime version from the CLI ("1.0.12 (from the CLI)") and no longer says "Up to date" beside "Not detected"; Model Routing says the gateway is not running at once, keeps the Prices tab, and reads again when the gateway is back.
- Overview just after a gateway start: the Scanners and Services cards say "no scan yet" and leave out empty fields where they printed a zero date; the Connectors card's Last Activity header says it counts since the gateway started.
- State pills (the Status column on Skills, Tools, Registries and elsewhere) are small-radius rectangles like the other badges, not ovals.
- State handling (CUST-507): an audit of states kept in separate flags closed these gaps. Upgrades: a change started just as a runtime upgrade began is refused, an upgrade does not start while a change or a gateway start, stop or restart is running, quitting during an in-app upgrade asks first, and a download for a release or channel that changed mid-download is no longer staged.
- Self-update: Cancel during an install stops it before any file is replaced and the window stays open until it has stopped; an install that fails unexpectedly says so and the window can close. Exit and Restart cannot run twice at once.
- Gateway: start, stop and restart from the tray, the automatic start and Activity Rerun cannot run at the same time; a Rerun follows administrator mode and checks that the gateway stays up. Restart Gateway as Administrator says when it left the gateway stopped. Turning administrator mode on or off applies to the next start at once. The tray and title no longer show "live" after monitoring is paused.
- Skills, MCP Servers, Plugins and Tools: a refresh, F5 or scope change during a running command no longer lets a second command run beside it.
- Alerts: the acknowledge and dismiss review stays open while its command runs and a split review no longer continues behind a closed dialog. The sidebar badge and tray keep runtime-only alerts after one failed read and mark them stale. Alert counts follow a filter change at once.
- Stale or failed reads no longer pass as fresh: the tray flyout marks hook and block numbers "(last read)", "Audit database unavailable" clears when the database can be read again, Logs Verdicts and Events no longer freeze behind slow reads, Agents no longer shows another agent's tree, and a page whose first load failed loads again when you return to it.
- Settings and Setup: page toggles no longer clear a typed runtime or archive path; the config editor's Reload closes the save review and waits for a running save; a failed AI Discovery tuning or connector batch run keeps your edits; a wizard run that fails unexpectedly says it failed.
- Clear stuck write: if a move or Put back fails half-way, the files already handled stay on record so Put back finds them; a data folder with very many write receipts no longer leads to a finished write being called stuck, and Overview says when the receipts could not all be checked.
- Overview rule-pack rows (the connector table's "Rule pack" column, the scoped Configuration row, "Policy posture", the scoped policy row) and the strict-pack
  fail-mode note now name the pack the runtime picks: the connector's entry before the global one, and `rule_pack` before `rule_pack_dir`. Before, only a
  connector's `rule_pack_dir` was read, so a `rule_pack: strict` (what `defenseclaw setup` writes) showed "default". A folder whose `defenseclaw-pack.json` posture
  differs from its name shows it in brackets, for example "team (strict)". This is not limited to 1.0.9.
- AI Discovery no longer offers "Set up Cowork protection" on a managed install, where `setup cowork` is refused (1.0.8 and later).
- Setup > Routing no longer offers `--enable` from DefenseClaw 1.0.5 on, where the runtime refuses it on native Windows, and shows the runtime's sentence (on 1.0.10 it adds that route-only
  routing of hook connectors is separate and shown on Overview); `--disable` and `--status` stay, and 1.0.0 to 1.0.4 keep the card as it was. `setup routing --status` and a bare
  `setup routing` (which only print the state) no longer say they restart the gateway, on every runtime that has the command; `setup tokenomics` (1.0.10) is shown as not restarting it.
- Hook refusals the runtime logs to `hook-failures.dropped` (1.0.7 and later) are no longer counted as policy blocks in the Overview blocks count and the hourly activity, on every runtime.
- A rollback to a release before 1.0.3 or 1.0.6 now also names the settings added in those releases, as the runtime's own upgrade table does.
- AI Discovery scan history lists only real scans again; 1.0.11 inventory records no longer appear as scans or push them out.
- AI Discovery's scan history and its line of counts are no longer empty on DefenseClaw 1.0.4 and later, which keep a scan's totals in `payload_json`
  and leave `structured_json` empty. Rows from older runtimes still read from `structured_json`.
- The Routing and Setup icons in the sidebar and page headers, and some card and button icons, showed a stray letter. They now use glyphs the bundled icon font draws.
- A hook block caused by an unverified gateway port now says so, instead of blaming a closed fail mode.
- Audit masks credentials as Logs does in the event detail, the inspector fields, the target and run columns and the copied line. Export still writes the stored values.
- The Audit inspector no longer says "(no structured payload)" for a native row that has a `payload_json` (runtime 1.0.4 and later).
- The live runtime detector tests are marked Live, so a default test run does not call a runtime.
- The rollback note for settings an older release refuses is shorter (199 characters for one setting) and keeps where today's file is and how to bring it back.

### Security
- Setup: a guardrail change reviewed for one connector always runs for that connector, even if the guardrail status is read again while the review is open (it could run for all connectors) (CUST-507).
- Managed installs keep their own defenseclaw.exe: the Settings "Use this defenseclaw.exe" value can no longer replace it (CUST-507).
- Hardening of the gateway connection (only the local gateway, owner-checked), of file and process handling, and of the
  repository itself: pinned CI actions, a read-only token everywhere except the release job, secret scanning, and dependency audits
  that fail the build.
- The app and its installer are not Authenticode-signed; releases are verified by SHA-256 and attestation (see `SECURITY.md`).

## [1.0.0]

