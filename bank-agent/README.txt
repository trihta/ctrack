Talerino Agent - Bank

Keeps the key to your bank on this computer. Talerino asks, this program reads your bank and answers. The key never leaves this computer.

1. Unpack this folder to a place where it can stay, for example C:\Users\you\ctrack-bank or ~/ctrack-bank.
2. In Talerino: Settings, Plugins, switch on Bank and choose your own computer. You get a command with a code.
3. Open a terminal in this folder and run it (PowerShell: .\ctrack-bank; Linux: ./ctrack-bank, without sudo):

     ctrack-bank pair https://your-ctrack-server ABCD-2345

   It makes your key, starts, and from then on starts by itself when you sign in to this computer.
4. Go on in Talerino.

Windows may warn that the program is unknown, because it isn't signed. SHA256SUMS on the download page has its checksum.

ctrack-bank status         how it is set
ctrack-bank start off      don't start by itself any more
ctrack-bank forget         end the approvals at the bank and delete the key

Your accounts are read while this computer is on and you are signed in. What the bank booked in between comes along later.
The key is in your own profile (Windows: %APPDATA%\ctrack-bank, encrypted for your Windows account; Linux: ~/.config/ctrack-bank).
If Talerino no longer knows this computer, the program stops and keeps the key. Get a new code in Talerino and run the pair command again.
A new computer gets a new key: remove your data of the plugin in Talerino, run ctrack-bank forget on the old computer, and set it up again. Your entries stay.
