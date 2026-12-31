<img src="icon.png" alt="CableDrop icon" width="128">

# CableDrop

Copies files from another computer to this PC over an Ethernet cable. The other computer only needs a web browser.

## Use it

1. Connect the two computers with an Ethernet cable.
2. Open `CableDrop.exe` on your PC. An address can take up to a minute to appear.
3. On the other computer, open a browser and type the whole address, including `http://`.
4. Enter the six-digit code, then choose or drag in your files or folders.
5. Wait until the page says **Finished**. It lists any file that could not be copied.

Files are saved in `Downloads\CableDrop`, in a new folder for each connection named like `Transfer yyyy-MM-dd_HH-mm-ss`.

## Checking received files

Every piece of a file is checked as it arrives, and a damaged piece is sent again. Once a whole file is saved, CableDrop reads it back from the disk and compares its SHA-256 with what was sent. The **Received files** list on the receiving PC shows each file's name, size and result:

- **Verified:** the saved file matches what was sent.
- **Failed:** the saved file is different. Send it again.
- **Not checked:** the file was moved, deleted or locked before it could be read back.

Hover over a file to see the details (including its SHA-256 checksum). Large files take a moment to check after they arrive.

Each transfer folder also gets a `CableDrop-Manifest.csv` log recording every file's relative path, size in bytes, source modified timestamp (UTC), received and verified timestamps (UTC), expected and actual SHA-256 checksums, verdict, and detail. Use it as a record of what was transferred and whether it arrived intact. It is an ordinary file that anyone can edit, so on its own it is not a secure audit trail.

If the manifest is open in Excel, new rows are added once you close it. If you close CableDrop first, they go into a second manifest next to it.

## First run: Windows Firewall

Windows may ask whether to allow CableDrop. Choose **Allow** and tick **Public networks**, because Windows usually treats a direct cable as public. This needs admin approval.

If no prompt appears and the other computer can't connect, an admin can run this in PowerShell after correcting the path:

```powershell
New-NetFirewallRule -DisplayName "CableDrop" -Direction Inbound -Action Allow -Protocol TCP -Program "C:\Path\To\CableDrop.exe" -RemoteAddress LocalSubnet
```

If someone chose Cancel on an earlier prompt, also delete the "CableDrop" block rules in Windows Defender Firewall, because a block rule overrides this one.

## If the page won't open

- **The other computer has a fixed network address.** On it, run `ipconfig` and find the Ethernet "IPv4 Address", for example `192.168.1.10`. On your PC, go to Settings > Network & internet > Ethernet > IP assignment > Edit > Manual. Use the same address with a different last number, for example `192.168.1.11`, and the same subnet mask. Leave the gateway blank. CableDrop will then show **Off**, so choose **Use this network anyway**. Set the address back to Automatic afterward.
- **The browser switches to `https://`.** Type the address again with `http://`.
- **The browser uses a proxy.** The address has to bypass it.

## Helpful tips

- Close files before sending them. A file locked by another program may not be readable.
- Empty folders and creation dates are not copied. Modified dates are.
- Transfers are not encrypted. Use a direct cable, not a shared network.
- CableDrop starts by itself only on a direct cable. On any other network it stays **Off** until you choose **Use this network anyway**. Unplugging the cable withdraws that choice.
- Windows treats received files like downloads, so Office may open them in Protected View and programs may show a warning. If you trust a file, right-click it, choose Properties and tick **Unblock**.
- Close CableDrop when you are done. It accepts connections only while it is open.
- For best performance, use a modern web browser. Internet Explorer 11 can send files but not whole folders. Older versions are not supported.
- If the cable drops out, the page keeps trying for about 5 minutes and continues where it stopped when the connection is reestablished.
- If CableDrop is closed partway through, reopen it and enter the new code on the same page. The unfinished file starts again.

To change the program, edit the files in `src` and run `src\build.cmd`.
