cTrack receipt agent
====================

Reads your receipt photos and PDFs for cTrack on this computer, with a local model. They never go to a
cloud service; the agent only talks to your own cTrack server.

What is in this folder
  ctrack-agent-gui(.exe)  the desktop app: start this one
  ctrack-agent(.exe)      the same agent for the command line and the background service
  llama/                  llama.cpp model server (MIT license)
  model/                  Qwen3-VL-2B-Instruct vision model (Apache-2.0)
  licenses/               licences of the bundled programs and libraries
  sample-receipt.png      a test receipt

Pairing adds agent.json: the settings, with this agent's secret token.

Put this folder where it can stay (not in Downloads), for example %LOCALAPPDATA%\ctrack-agent on Windows
or ~/ctrack-agent on Linux.

With the desktop app
  1. In cTrack, open Settings > Receipt reading and get a pairing code. It looks like ABCD-2345.
  2. Start ctrack-agent-gui. Type the address of your cTrack server and the code, and click Pair.
     Windows may warn because the program is not signed: More info > Run anyway.
     Your receipts are now sent to this agent. You can switch back, or share the agent with a
     community, in cTrack's settings.
  3. Click Start. Closing the window leaves the agent in the tray; Quit there stops it.
     Or click Install service: it then runs whenever the computer is on, without anyone signed in.

On the command line (Windows PowerShell: .\ctrack-agent, Linux: ./ctrack-agent)
  ctrack-agent read sample-receipt.png       a test; the first time takes about a minute
  ctrack-agent pair https://your-ctrack-server ABCD-2345 --name "Home PC"
  ctrack-agent run                           leave it running; Ctrl+C stops it
  ctrack-agent status                        checks settings and the connection
  ctrack-agent service install               background service: on Windows in an administrator
                                             terminal, then "service start"; on Linux with sudo
  Also: service status | stop | start | uninstall

Upgrading
  1. Stop the old agent (Stop and Quit in the app). If the service is installed, remove it from the old folder.
  2. Unpack the new version into a new folder, on Windows inside your user profile (%LOCALAPPDATA%).
  3. Copy only agent.json from the old folder: it holds the pairing.
  4. Start the new version, install the service again if you used it, delete the old folder.
  Never run both.

It reads photos (JPEG, PNG, TIFF) and PDFs of up to 5 pages without a password, and looks for new receipts
every 10 seconds. Receipts uploaded while the computer is off are read when it is back. Only one agent runs
per folder.

Needs: 64-bit Windows 10+ or Linux (glibc); about 3 GB of free RAM. Windows also needs the Microsoft Visual C++
Redistributable (x64), which many computers have: https://aka.ms/vs/17/release/vc_redist.x64.exe
Full guide: docs/receipt-agent.md in the ctrack repository.
