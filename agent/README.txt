ctrack receipt agent
====================

Reads your receipt photos for ctrack on this computer, with a local model. Receipt photos
never go to a cloud service; only the agent's own connection to your ctrack server is used.

What is in this folder
  ctrack-agent(.exe)   the agent
  agent.json           settings (server address and this agent's secret token after pairing)
  llama/               llama.cpp model server (MIT license)
  model/               Qwen3-VL-2B-Instruct vision model (Apache-2.0)
  licenses/            licences of the bundled programs and libraries
  sample-receipt.png   a test receipt

1. Test it (optional, takes a minute the first time)
     ctrack-agent read sample-receipt.png

2. Pair it with your account
   Get a pairing code in ctrack (receipt agent settings). It looks like ABCD-2345.
     ctrack-agent pair https://your-ctrack-server ABCD-2345 --name "Home PC"
   Your receipts are now sent to this agent. You can switch back, or share the agent with a
   community, in ctrack's settings.

3. Run it
     ctrack-agent run
   Leave it running (or start it at login). It checks for new receipts every 10 seconds.
   Only one agent runs per folder; while it runs, status.json shows what it is doing.
   Receipts uploaded while the computer is off are read when it is back.

4. Or run it in the background, without anyone signed in (Windows and Linux)
     Windows, administrator terminal:  .\ctrack-agent service install
                                       .\ctrack-agent service start
     Linux:                            sudo ./ctrack-agent service install
   Also: service status | stop | start | uninstall. Put this folder where it will stay first.

Needs: 64-bit Windows 10+, Linux (glibc), or macOS on Apple silicon; about 3 GB of free RAM.
macOS: if the system refuses to open it, run:  xattr -dr com.apple.quarantine .
Full guide: docs/receipt-agent.md in the ctrack repository.
