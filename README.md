# backer
This is a backup tool for the a little more advanced use cases.
- several workstations
- different cloud providers
- local NASses
- independent users

Frontends and services both come in dotnet c#: Blazor Server (`frontend/Poe`) on
the web, Avalonia (`YourBacker`) on the desktop, ASP.NET Core for the API and the
agent.

Makes heavy use of rclone and other industry proven tools.
![image](https://github.com/user-attachments/assets/883978a2-605f-4068-a06e-205ac14b6295)

## Installation

The [releases](https://github.com/tweggen/backer/releases) have an installer for Windows and, from 1.4.0
on, a package for Debian and Ubuntu (64 bit Intel or AMD):

```bash
sudo apt install ./backer_<version>_amd64.deb
```

Then open YourBacker from the application menu and log in. More about the agent on Linux, its logs and how
to remove it is in [docs/BACKERAGENT_CONFIGURATION.md](docs/BACKERAGENT_CONFIGURATION.md#the-agent-on-linux-debian-package).
