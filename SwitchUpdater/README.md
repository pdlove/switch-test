# SwitchUpdater

Web-based tool that upgrades FortiSwitch and Cisco CBS (250/350) switches over SSH, using its own built-in TFTP server,
and backs up their configuration. It runs on Windows, Linux and macOS (.NET 10).

Run it on the machine that serves TFTP today, then open `http://<server>:5280`.

```
dotnet run                                    # from source
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
dotnet publish -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true
```

## Access
- **No `UiPassword` set (default):** the UI only answers requests from the same machine (`http://localhost:5280`).
- **To use it from other machines,** set a password in `appsettings.json` (`"UiPassword": "..."`),
  or start it with `--UiPassword=...` or the environment variable `UiPassword=...`.
  Everyone then has to log in.
- **Listen address/port:** `Urls` in `appsettings.json` (default `http://*:5280`).
  Plain HTTP sends switch passwords across the network unencrypted, so prefer HTTPS: configure a Kestrel certificate or put a reverse proxy in front.
  Don't put a proxy on the same machine without setting `UiPassword`; the proxy's requests would look local and get in without logging in.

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
- **TFTP address given to switches:** leave it empty to use this server's address on the route to each switch.
  Set it explicitly to override that, or when using an external TFTP server (progress and backup checks are then unavailable).

## Stages per switch
1. **Starting**: SSH login (handles the CBS in-shell `User Name:`/`Password:` prompts and the Forti login banner)
2. **Fetching Switch Information**:
   - type check: a switch listed with the wrong type is refused
   - hostname, read on first connection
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

## Switch list
```
# host[:port], type, name, firmware file, subnet
10.0.1.10, fortiswitch, , FSW_148F-v7-build0453-FORTINET.out
10.0.1.20, cbs
10.0.2.20, cbs, access-sw2, , building-B
```
- Without a name, the switch's hostname is used.
- Without a subnet, it's calculated from the IP and the prefix length (default /24).

## Default commands (editable on the FortiSwitch / Cisco CBS tabs)
| | FortiSwitch | Cisco CBS |
|---|---|---|
| Backup | `execute backup config tftp {backupfile} {tftp}` | `copy running-config tftp://{tftp}/{backupfile}` |
| Upgrade | `execute restore image tftp {firmware} {tftp}` | `boot system tftp://{tftp}/{firmware}` then `reload` |
| Version | `get system status` | `show version` |

Backups are named `{hostname}_{date}_{time}.conf/.cfg` by default.

## Data
- **Settings:** a SQLite database, `settings.db`, in `%APPDATA%\SwitchUpdater` or `~/.config/SwitchUpdater`.
  Passwords are never saved. Missing passwords are asked for when you press Start.
- **Run output:** each run writes the full SSH transcript per switch and a `summary.csv` to the log folder.
