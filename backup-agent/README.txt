Talerino backup
=============

Saves full copies of your Talerino data in a folder on this computer, on the schedule you set in Talerino. This computer only
makes outgoing connections to your Talerino server; nothing listens here.

1. Unpack this folder where it can stay: %LOCALAPPDATA%\ctrack-backup on Windows, ~/ctrack-backup on Linux.

2. Get a code in Talerino, Settings > Agent - Backup, and run here (Windows PowerShell: .\ctrack-backup, Linux: ./ctrack-backup):
     ctrack-backup pair https://your-ctrack-server ABCD-2345

3. In Talerino, choose the folder, how often, and how many copies are kept. The folder must exist.

4. Run it:
     ctrack-backup run               as long as this window is open
   or in the background, without anyone signed in:
     Windows, administrator terminal:  .\ctrack-backup service install
     Linux:                            sudo ./ctrack-backup service install
   Also: service status | stop | start | uninstall, and "ctrack-backup status" shows the copies.

The copies are in "Talerino backups" inside your folder. Only that folder is written to, and only this program's own copies are
ever deleted. Whatever is set, these stay: the newest three, one a day for a week, and one a month for three months. The service may write to the folder it was installed with. After choosing another
one in Talerino, allow it once:  ctrack-backup service allow <folder>

Folders on other computers (Windows, \\nas\backup): confirm them once with "ctrack-backup allow-share \\nas\backup", and use
"run": the Windows service can't reach them, because it has no user of its own there. Or use a Linux computer with the share mounted.

Your copies are not encrypted: they hold everything you have in Talerino. The backup of a whole server is encrypted; keep the
recovery key somewhere else.

Upgrading: service uninstall, unpack the new version over this folder, service install. backup.json holds the pairing.

Needs: 64-bit Windows 10 or later, or Linux (glibc). Guide: docs/backups.md in the Talerino repository.
