# SwitchUpdater

Web-based tool that upgrades switches over SSH, using its own built-in TFTP server, and backs up their configuration.
FortiSwitch, Cisco CBS250/350 and Cisco CBS220 are built in; other models can be added as switch types without code changes. It runs on Windows, Linux and macOS (.NET 10).

Run it on the machine that serves TFTP today, then open `http://<server>:5280`.

```
dotnet run                                    # from source
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
dotnet publish -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true
```

## Access
- **Starting it remotely:** SSH to the server and run it (`./SwitchUpdater`, or `dotnet run` from source).
  The console then lists the addresses to open from your own browser, e.g. `http://192.168.1.10:5280`.
  The published binary can be started from any directory.
- **Password:** everyone logs in with the UI password.
  - **First launch:** a random password is generated and printed on the console, once. Only a salted hash is stored (in `settings.db`).
  - **Change it:** Settings tab → Web UI password, or on the server console:
    ```
    ./SwitchUpdater set-password       # prompts for a new one (or: echo 'newpass' | ./SwitchUpdater set-password)
    ./SwitchUpdater reset-password     # generates and prints a new random one
    ```
    These work while the server is running. Changing the password logs out all other browser sessions within a few seconds.
  - **Override:** `--UiPassword=...`, the environment variable `UiPassword`, or `"UiPassword"` in `appsettings.json` replaces the stored password
    (and then can't be changed from the UI). Prefer `set-password`, which keeps the password out of files and shell history.
- **Listen address/port:** `Urls` in `appsettings.json` (default `http://*:5280`, all interfaces).
  Plain HTTP sends passwords across the network unencrypted, so prefer HTTPS: configure a Kestrel certificate or put a reverse proxy in front.
- **Keep it running after you log out of SSH:** use `nohup ./SwitchUpdater &`, `tmux`/`screen`, or a systemd service.
  As a service, the generated password is in the journal (`journalctl -u <service>`). Or just run `reset-password`.

## Built-in TFTP server
- **Port:** listens on UDP 69 by default (Settings → Built-in TFTP server). Stop any other TFTP service first.
  - Linux: ports below 1024 need root, or `sudo setcap cap_net_bind_service=+ep ./SwitchUpdater` on the published binary.
  - Windows: allow UDP 69 in the firewall.
- **Firmware folder:** files are served from here. Point it at your existing TFTP directory if you like.
  Other devices can still download from it, as with any TFTP server.
- **Backup folder:** uploaded configs land here. Uploads are only accepted from switches in the current run (configurable).
  Names are restricted to letters, digits, `.`, `_` and `-`, existing files are never overwritten, and the folder is never served back over TFTP.
- **Supported options:** the `blksize`, `tsize` and `timeout` options, and block-number rollover, so images over 32 MB work.
- **Progress:** firmware download progress (%) appears on each switch. The transfer is matched by the switch's IP address, or by file name if the switch connects from another address.
- **Slow or lossy links:** a block that isn't acknowledged is sent again after about two measured round trips,
  with the wait doubling on each further resend up to the "longest wait" setting. The TFTP transfers table shows each transfer's round-trip time and how many blocks were resent.
  Settings → Built-in TFTP server also has the resend limit and a maximum block size; lower the block size (e.g. 1200) if downloads stall over a VPN.
- **TFTP address given to switches:** leave it empty to use this server's address on the route to each switch.
  Set it explicitly to override that, or when using an external TFTP server (progress and backup checks are then unavailable).

## Firmware files
The **Firmware** tab manages the images in the built-in TFTP server's firmware folder:
- **Upload…** (or drag files onto the page) sends images of any size with a progress bar. Names may use letters, digits, `.`, `_` and `-`.
  An upload is written to a temporary file and only replaces an existing image (after you confirm) once it has fully arrived.
  It is refused if the disk doesn't have room for it.
- **Used by** shows which switch types use a file as their default and which switches in the list name it. Images the settings or the
  list refer to but that are missing from the folder are listed above the table.
- **Target version:** the version the image installs, as the switch reports it (part of it is enough, e.g. `2.0.2.8` or `v7.4.3`).
  Every switch that gets the file, whether as its type's default or named in the switch list, is checked against it:
  it is skipped if it already runs that version (when "Skip switches already on the target version" is on), and after the reboot
  it must report it. **use …** fills it in from a version in the file name. Enter saves, an empty value clears it.
  Files without one fall back to the switch type's target version. Renaming a file keeps its version; replacing or deleting it clears it.
- **Checksums** calculates MD5 and SHA-256, to compare with the values the vendor publishes for the image.
- **Default for…** makes a file a switch type's default firmware.
- **Rename…** keeps types that used the old name pointing at the file (switch-list entries that name it must be edited by hand).
- **Delete** asks first, mentioning what still uses the file.
- A file can't be deleted, renamed or replaced while a switch is downloading it, or while a switch in the current run still needs it.
- Files can still be copied into the folder directly; the tab shows them too. The configuration backup folder is never shown or touched.

Anyone who can log in to the web UI can manage firmware: there is a single UI password, no separate administrator role.

## Configuration archive and diffs
Every configuration backup the built-in TFTP server receives during a run is also stored in one place, the config archive
(`configs.db` in the data folder), as a new version of that switch (identified by its address). The backup file itself stays in the
backup folder as before. Each new version is compared with the switch's previous one straight away:
- the Run table shows **config +3 −1** next to the switch when its configuration changed, and its details say
  "+3 −1", "unchanged" or "first backup", with a link to the diff; the log lists it too;
- the **Configs** tab lists every switch with backups (searchable), its history with the changes per backup, and a colored diff
  of any backup against the previous one, or against any older one. **Whole config** shows the full file with the changes marked,
  and **Download** saves that version.
- **Ignore in config diffs** (Switch types → Advanced) leaves out lines that change on every save, so they don't show up as changes.
  FortiSwitch ignores `^#conf_file_ver=` by default (after "Restore default commands and patterns" on an existing installation).

**Templates (golden configs):** each switch type can have several named reference configurations, one of them the default
(Switch types → a type → **Templates**). Every switch's newest backup is checked against its template: the one named in the switch list's
6th column, otherwise its type's default.
- the result is **missing** lines (in the template, not on the switch) and **extra** lines (on the switch, not in the template).
  Tick **Extra lines OK** for a template that only lists what must be present.
- in a template, `{hostname}`, `{name}`, `{host}` and `{model}` are filled in per switch, and `{*}` matches any text, e.g.
  `hostname {hostname}` or ` ip address {*}`. Each template also has its own "ignore lines matching" regex.
- results show on the Run tab after each backup ("template: 1 missing"), on the Configs tab per switch (✓ access, or "access: 1 missing"),
  and per template on the Templates subtab ("3 of 4 match"). On the Configs tab, **compared with** can show a backup against any
  of its type's templates.
- **Add template…** uploads a file and asks for its name; templates can be replaced, renamed, downloaded, deleted, and made the default.
  The first template of a type is its default; deleting the default makes another one the default. A switch that names a template that
  doesn't exist is reported as such, not checked against the default.

**Compare configs** (top of the Configs tab) compares one baseline with one or more other configs at once:
- add backups with **baseline** / **+ compare** in a switch's history, **Compare latest of listed switches** (the newest backup of every
  switch the filter shows, e.g. all `access-` switches), or **Add files…** from your computer, such as a template.
  Uploaded files are only compared, not stored. The first config added is the baseline; click another one to make it the baseline.
- each config is listed against the baseline as **+added −removed** or **identical**, and opens to its diff
  (`−` lines are only in the baseline, `+` lines only in the other config). **Whole config** shows complete files.
- **ignore lines matching** hides lines that are expected to differ between switches, e.g. `^hostname|ip address`.
  Each switch type's "ignore in config diffs" regex also applies.

For a backup-only run, untick Upgrade, Pre-cmds and Post-cmds on the Run tab and keep Backup ticked.
The archive needs the built-in TFTP server (with an external TFTP server the files never reach this program).
Configurations contain secrets such as password hashes and SNMP communities: protect the data folder, and its backups, accordingly.

## Selected switches
Tick switches in the Run table (shift-click ticks a range, the header box ticks all). While any are ticked:
- **Start N selected** runs only the ticked switches that are pending.
- **Reset N selected** and **Retry failed (selected)** only touch the ticked switches.
- **Run script on N selected…** sends commands to them (below).

With nothing ticked, the buttons act on the whole list as before. **Reset all** asks first if any switch has results.
Applying a changed switch list clears the ticks, because switches are renumbered.

## Run a script on selected switches
Tick switches, then **Run script on N selected…**.
- **Commands:** one per line, e.g. `execute reboot` (FortiSwitch) or `reload` (CBS). (y/n) prompts are answered and `{hostname}`-style placeholders work.
- **Order:** the same subnet scheduling as an update run applies. The type check runs first, so a wrong-type entry never gets the commands.
- **Errors:** a command that reports an error stops the script on that switch.
  The connection closing during the last command (a reboot) counts as success.
- **Wait for each switch to come back online (optional):** polls until SSH login works again, using the reboot timeout setting.
  The next switch in the same subnet then only starts once the previous one is back.
- **Status and logs:** the selected switches' status is reset for the script run. Logs go to a run folder ending in `_script`.

## Timeouts (Settings tab)
- **SSH connect timeout / Connect attempts:** per connection attempt; wrong passwords are never retried.
- **Command timeout:** every ordinary command, including the configuration backup.
- **Firmware download/upgrade timeout:** with the built-in TFTP server, time during which the download is moving data isn't counted,
  so slow sites only fail if the transfer actually stalls.
- **Reboot timeout:** how long to wait for the switch to come back.
- Timeout errors name the setting to raise.

## Stages per switch
1. **Starting**: SSH login (handles the CBS in-shell `User Name:`/`Password:` prompts and the Forti login banner)
2. **Fetching Switch Information**:
   - type check: a switch listed with the wrong type is refused (the message says which type it looks like)
   - `auto` switches: the type is detected instead (see Switch types)
   - hostname, read on every connection (a renamed switch gets its new name)
   - current version
   - if the switch already runs the target version, the upgrade and the pre/post-update commands are skipped
3. **Backing Up Configuration**: backup commands; with the built-in TFTP server, the file must actually arrive
4. **Running PreCommands**: an error aborts that switch (configurable)
5. **Downloading File**: shows % from the built-in TFTP server
6. **Validating File**: the switch checks the image and writes it to flash
7. **Rebooting for update**: waits for the switch to go down, then polls SSH. Changed SSH host keys are accepted.
8. **Verifying Version**: compares against the target version
9. **Running Post Commands**

At most *N* subnets are processed at once, and only one switch per subnet at a time. Each subnet runs in list order.

## Staged deployments
For switch types that can install firmware without rebooting, the update can be split into two runs, chosen with the
firmware mode next to **Upgrade** on the Run tab:
1. **Stage only (no reboot)**, e.g. during the day: backup, then the type's *stage commands* download and install the image.
   The switches keep running. Pre/post-update commands are not run.
   Types without stage commands are skipped with a warning; switches already on the target version or already staged are skipped too.
2. **Activate staged**, in the maintenance window: backup, pre-update commands, the *activate commands* (reboot),
   version check, post-update commands. Switches with nothing staged (or a different firmware staged, or a type that can't stage)
   get a full update instead, so one Activate run finishes the whole list.

What is staged is remembered per switch address in `settings.db`, so it survives restarts and list edits. The Run table shows
`staged: <file>` in the After column; the switch details have a **Forget** link for when an image was activated or removed by hand.
Once staged, the new image becomes active at the *next* reboot, whatever causes it.

All built-in types can stage:
- **FortiSwitch:** `execute stage image tftp {firmware} {tftp}`, then `execute reboot`. This needs FortiSwitchOS 7.4 or later;
  on 7.0 the stage command fails (nothing is changed). For 7.0, use `execute restore secondary-image tftp {firmware} {tftp}` to stage
  and `execute set-next-reboot secondary` + `execute reboot` to activate, after `set image-rotation disable` under `config system global`.
- **Cisco CBS250/350:** `boot system tftp://{tftp}/{firmware}`, then `reload`.
- **Cisco CBS220:** copies the image into the slot that isn't running and selects it with `boot system`, then `reload`.

These commands come from the vendors' CLI references and were checked against simulated switches, not real ones:
try a stage and an activate on one switch of each kind before a wide rollout.

## LLDP neighbors, ARP and MAC tables (net-loom compatible)

Tick **Tables** on the Run tab: each switch's LLDP neighbor table, ARP table and MAC address table are collected right
after the backup (with Backup and Upgrade off, a run only collects tables). The **Tables** tab shows each switch's newest
collection (the last 20 are kept; pick an older one under "collected"), with a filter, the MAC table's IPs from the ARP
table, and the raw command output for checking the regexes. A failing command or regex only costs that table (Warning).

The records are net-loom's, so the data can go straight into net-loom:

| SwitchUpdater | net-loom (source of the shape) |
|---|---|
| LLDP neighbors, learned MACs | `NetSeenConnection` (`DetectionType` `Lldp` / `Mac`), NetLoom.Common/ScanContracts.cs |
| ARP entries | `NetSeenArp`, NetLoom.Common/ScanContracts.cs |
| MAC table entries | `MacTableEntry`, NetLoom.SwitchModules/Modules/InventoryModuleContracts.cs |

- Values follow net-loom's switch modules: MAC addresses lower-case `aa:bb:cc:dd:ee:ff`; MAC entry status `learned`
  (dynamic) or `static`; learned MACs on ports with a known ifIndex are also `Mac` connection observations.
- **Export for net-loom** (one switch, or all): JSON whose `devices[].inventory` deserializes as net-loom's
  `InventoryResult` (camelCase, enums as strings, as net-loom's API). Extra fields (`localPortName`, `portName`,
  `vlanId`, `remotePortDescription`) are ignored by net-loom.
- SwitchUpdater has no locations or networks: every switch is in net-loom's **Default** location and **Default** network
  (0.0.0.0/0), stated in the export.
- **Commands** (Switch types → **Tables**): per table a command and a regex with named groups; every match is a row.
  - ifIndex (optional): `port`, `index`. Without `index`, ports are numbered in order (as net-loom does for FortiSwitch).
  - LLDP: `port` (local), `chassis`, `portid`, `portdesc`, `sysname`, `mgmtip`; optional block separator for
    multi-line output (FortiSwitch).
  - ARP: `ip`, `mac`, `port`, `vlan`. MAC table: `mac`, `vlan`, `port`, `flags`.
  - A command can list fallbacks: `a || b` runs `b` when the switch rejects `a` (error regex), e.g. a command renamed
    between firmware versions.
  - A type without table commands gets a Warning when Tables is ticked, rather than silently collecting nothing.
- **Built-in:**
  - **FortiSwitch:** net-loom's commands and formats (`diagnose switch physical-ports summary`,
    `get switch lldp neighbors-detail`, `get system arp`, `diag switch mac-address list`).
  - **CBS220:** net-loom's commands and formats (`show snmp mib ifmib ifindex`, `show lldp neighbor`, `show arp`), plus
    `show mac address-table`; LLDP, ARP and MAC table checked against a real CBS220's output.
  - **FortiGate** (a firewall, but the best ARP source: every routed subnet): net-loom's commands and formats —
    `get system arp`, LLDP from `diagnose lldp rx neighbor details || diagnose lldprx neighbor details` (FortiOS 7.6 /
    older; needs `set lldp-reception enable` on the interfaces), ifIndex from the order of `get system interface`
    (tunnels left out, as net-loom does). No MAC table. Backup and firmware update as on a FortiSwitch, no staging.
    With VDOMs, add `config vdom` and `edit <vdom>` as session init commands.
  - **CBS250/350:** from Cisco's documented formats (net-loom has no parser for them yet), not checked against a real switch.
  - Check a new type with one switch and the Command output view.
- Long tables that page (`--More--`) are read to the end; the `--More--` is left out of the output.
- Stored in `tables.db` (tables `Collections`, `ArpEntries`, `ConnectionObservations`, `MacTableEntries`, `IfIndexes`,
  `RawOutputs`), with the record properties as column names.

## Switch types
Everything vendor-specific is on the **Switch types** tab. Each type has three subtabs:
**General** (name, login, firmware, how to recognise the switch, and Test on a switch), **Commands** (pre/post-update, staging,
backup and upgrade commands, prompts and errors) and **Templates** (config templates and what to ignore when comparing configs).
- **New type…** starts blank, as a copy of an existing type, or from built-in defaults. Give it a name and a key (the word used in the switch list).
  Other names (aliases) can also be accepted in the list.
- **Test on a switch** logs in with the type's settings (saved or not) and runs only the session init, identify and version commands.
  It shows what the identify, hostname and version regexes found, and which other types would also match. Nothing is changed on the switch.
- **Detection:** switches listed as `auto` (or with no type) are matched against each type's identify regex, in the order of the list
  (use ↑/↓ to change it). One login is made per username/password/port in use; a rejected login just moves on to the next type.
  Starting a run with `auto` switches asks for the passwords of all detectable types.
- **Answers to specific prompts** (Commands): one `regex => answer` per line, checked before the generic (y/n) answer;
  `{enter}` sends Enter. The CBS220 uses it to answer **y** + Enter to "Boot from this image the next time you reload
  the switch? (y/n)" after copying firmware (and **n** to a "reboot now? (y/n)" offer), and to confirm `reload`'s `[confirm]`.
  If the switch doesn't react to an answer sent without Enter (no new line within a few seconds), Enter is pressed.
- **Placeholders read from the switch:** one `name: command => regex` per line. After the switch is identified, the command runs
  and the regex's first group becomes `{name}` in all commands. The CBS220 uses
  `inactiveimage: show bootvar => …Not active` to copy firmware into the image slot that isn't running.
  If a placeholder can't be read, any command that uses it fails instead of running. **Test on a switch** shows the values.
- **Restore default commands and patterns** is available for the built-in types.
- **Built-in types** (FortiSwitch, Cisco CBS250/350, Cisco CBS220) are defined in [`SwitchTypes/`](SwitchTypes/) in the same JSON format as an export,
  and compiled into the program as resources. A new settings database gets them on first launch; after that, the database's
  copy is what's used, so updating a built-in file never overwrites an installation's edits ("Restore default commands and patterns"
  reads the built-in file). A built-in type added in a newer version (like the CBS220) is added to existing databases once;
  if you delete it, it stays deleted. To add another built-in type, add a `NN-name.json` file there; the number sets its place in the list.

### Switch type files (import / export)
**Export** downloads the selected type as JSON, **Export all** downloads every type in one file, and **Import…** adds or updates
types from one or more `.json` files. Importing a type whose key already exists asks before overwriting it.
Passwords are never exported, and a password in an imported file is ignored.

A file holds one type, an array of types, or an exported file. Writing one by hand is easiest with `basedOn`,
which starts from an existing or built-in type, so only the differences are needed:
```jsonc
// switch-type-cbs-lab.json
{
  "basedOn": "cbs",                         // copy everything from the Cisco CBS type (except its aliases)...
  "key": "cbs-lab",                         // ...then change these
  "displayName": "CBS lab",
  "aliases": ["lab-switch"],                // optional; a list or "a, b"
  "targetVersion": "3.4.1",
  "postUpdateCommands": ["write memory"]    // commands: a list of lines, or one string with \n
}
```
- `key` is required. Without `basedOn`, fields that are left out are empty, apart from generic defaults (port 22, user `admin`).
- Field names are the ones in an export: `username`, `port`, `firmwareFile`, `targetVersion`, `backupFileName`, `sessionInitCommands`,
  `identifyCommand`, `identifyPattern`, `hostnamePattern`, `versionCommand`, `versionPattern`, `backupCommands`, `preUpdateCommands`,
  `upgradeCommands`, `postUpdateCommands`, `stageCommands`, `activateCommands`, `errorPattern`, `confirmResponse`.
  A misspelled field is reported, not ignored.
- `//` comments and trailing commas are allowed. Remember to double backslashes in regexes (`"\\d+"`).
- The file is checked like the Save button (unique keys and names, valid regexes); if anything is wrong, nothing is imported.

## Switch list
```
# host[:port], type, name, firmware file, subnet, config template
10.0.1.10, fortiswitch, , FSW_148F-v7-build0453-FORTINET.out
10.0.1.20, cbs
10.0.2.20, cbs, access-sw2, , building-B
10.0.2.30
10.0.2.31, auto, access-sw3
```
- The type is a type's key, name or alias (e.g. `fortiswitch`, `forti`, `cbs`, `cisco`, `cbs220`). Without one, or with `auto`, it is detected.
- Without a name, the switch's hostname is used.
- The config template is one of the type's templates (by name); without one, the type's default template is used.
- The list is only the text above: it is read again on every start and every Apply. What is learned from each switch
  (hostname, model, detected type, last seen firmware version, and the last thing done to it with its result and time)
  is saved per address and comes back after list edits and restarts. The Run tab shows it in **Before** (greyed: last seen version)
  and **Last activity**.
- Without a subnet, it's calculated from the IP and the prefix length (default /24).

## Default commands (editable on the Switch types tab)
| | FortiSwitch | Cisco CBS250/350 | Cisco CBS220 |
|---|---|---|---|
| Identify | `get system status` | `show system` | `show version` (Model Number) |
| Backup | `execute backup config tftp {backupfile} {tftp}` | `copy running-config tftp://{tftp}/{backupfile}` | `copy running-config tftp://{tftp}/{backupfile}` |
| Upgrade | `execute restore image tftp {firmware} {tftp}` | `boot system tftp://{tftp}/{firmware}`, `reload` | `copy tftp://{tftp}/{firmware} flash://{inactiveimage}`, `boot system {inactiveimage}` (config mode), `reload` |
| Stage | `execute stage image tftp {firmware} {tftp}` | `boot system tftp://{tftp}/{firmware}` | as Upgrade, without `reload` |
| Activate | `execute reboot` | `reload` | `reload` |
| Version | `get system status` | `show version` | `show version` |

Backups are named `{hostname}_{date}_{time}.conf/.cfg` by default.

## Data
- **Settings:** a SQLite database, `settings.db`, in `%APPDATA%\SwitchUpdater` or `~/.config/SwitchUpdater`.
  Missing switch passwords are asked for when you press Start.
- **Switch passwords:** kept in memory only, unless you tick **Remember** (on a type's page, or in the password prompt at Start).
  Remembered passwords are encrypted and stored in `settings.db` (table `saved_passwords`), so they survive restarts.
  - The encryption keys are in the `keys` folder next to `settings.db`. On Windows they are protected with DPAPI for the
    account running SwitchUpdater; on Linux/macOS the folder is readable only by that account.
    Anyone who can read both `settings.db` and `keys` as that account can recover the passwords, so restrict access to the data folder
    and keep it out of shared backups.
  - Copying `settings.db` to another machine or user doesn't carry the passwords over: they can't be decrypted there
    and are simply asked for again.
  - **Forget** on a type's page removes the password from memory and from the database. Setting a password without Remember
    also deletes the saved copy, and deleting a type deletes its saved password.
  - The same keys sign the login cookie, so restarting the server no longer logs browsers out (once, after upgrading, everyone logs in again).
- **Changing switch passwords:** set a **New password** on the type's General page (Remember works as for the password).
  Every switch of that type then ends up with it:
  - Logins try the new password first, then the password (one try each, to keep failed logins few).
  - A switch that still accepts the old password gets the type's **Change password commands** (Commands tab; `{username}`,
    `{newpassword}`), then the **After a password change** commands (e.g. save the configuration). A second login with the
    new password must then work, or the switch fails and keeps its old password; the first session stays open meanwhile.
  - A switch that says the password has expired ("Your password is aged out", e.g. a CBS220 with password aging) is given the
    new password at login (both "Enter new password" and "Confirm new password"), then the after-change commands run.
  - If the switch refuses the new password (length, complexity, reuse), it fails with the switch's reason.
  - The new password is masked (********) in logs. Without a new password, an expired one fails with a message saying so.
  - When every switch has it, **Make it the password** turns the new password into the password.
  - Built-in commands: CBS220 `username {username} privilege 15 algorithm-type sha256 secret {newpassword}`,
    CBS250/350 `username {username} password {newpassword} privilege 15` (both then `copy running-config startup-config`),
    FortiSwitch `config system admin` / `edit {username}` / `set password {newpassword}` / `end`. They set privilege 15:
    change them if the login has a lower level. Check them on one switch first.
  Settings from versions before switch types existed are carried over to the built-in types automatically.
- **Staged firmware:** the `staged` table in `settings.db` (switch address, firmware file, time).
- **Configuration archive:** `configs.db` next to `settings.db` (every received backup, per switch).
- **Tables:** `tables.db` next to `settings.db` (LLDP/ARP/MAC collections, the newest 20 per switch).
- **Switch information:** the `switch_state` table in `settings.db` (per address: hostname, model, type, version, last activity).
- **Run output:** each run writes the full SSH transcript per switch and a `summary.csv` to the log folder.
