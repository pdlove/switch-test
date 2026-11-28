# SwitchUpdater

Upgrades FortiSwitch and Cisco CBS (250/350) switches from a TFTP server over SSH and backs up their configuration.
.NET 10 + Avalonia, so it runs on Windows, Linux, and macOS.

```
dotnet run                                    # run from source
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## Workflow per switch
1. SSH login (handles the CBS in-shell `User Name:` / `Password:` login and Forti `Press 'a' to accept` banners)
2. Session init commands (CBS: `terminal datadump`)
3. **Type check**: the identify command's output must match the expected type, so a switch with the wrong type in the list is refused
4. **Hostname** (first connection): read from `Hostname:` (FortiSwitch `get system status`) or `System Name:` (CBS `show system`), falling back to the CLI prompt. It replaces the name when the list doesn't give one, and is available as `{hostname}`
5. Read current version
6. Backup config to TFTP
7. Pre-update commands (an error aborts that switch, configurable)
8. Upgrade commands. The last one must reboot the switch. (y/n) prompts are answered and `--More--` paging is skipped
9. Wait for the reboot, poll the SSH port, log in again, and check the version against the target
10. Post-update commands

At most *N* subnets are processed at once, and only one switch per subnet at a time. Each subnet is worked through in list order.

## Switch list
```
# host[:port], type, name, firmware file, subnet
10.0.1.10, fortiswitch, core-sw1, FSW_148F-v7-build0453-FORTINET.out
10.0.1.20, cbs, access-sw1
10.0.2.20, cbs, access-sw2, , building-B
```
If the subnet is left out, it is calculated from the IP and the prefix length (default /24).

## Default commands (editable on the FortiSwitch / Cisco CBS tabs)
| | FortiSwitch | Cisco CBS |
|---|---|---|
| Backup | `execute backup config tftp {backupfile} {tftp}` | `copy running-config tftp://{tftp}/{backupfile}` |
| Upgrade | `execute restore image tftp {firmware} {tftp}` | `boot system tftp://{tftp}/{firmware}` then `reload` |
| Version | `get system status` | `show version` |

## Output
Each run writes `<log folder>/<timestamp>/<switch>.log` (the full SSH transcript) and `summary.csv`.
Settings are stored in a SQLite database, `settings.db`, in the user's AppData folder (`%APPDATA%\SwitchUpdater` or `~/.config/SwitchUpdater`).
Passwords are never saved. When you press Start, you're asked for any password that's missing for the switch types in the list.
The default backup file name is `{hostname}_{date}_{time}.cfg`/`.conf`, using the hostname read from the switch.
