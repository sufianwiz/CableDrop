# Cable Drop

Copies files from another computer to this PC over an Ethernet cable. The other computer only needs a web browser.

## Use it

1. Connect the two computers with an Ethernet cable.
2. Open `CableDrop.exe` on your PC. An address can take up to a minute to appear.
3. On the other computer, open a browser and type the whole address, including `http://`.
4. Enter the six-digit code, then choose or drag in your files or folders.
5. Wait until the page says **Finished**. It lists any file that could not be copied.

Files are saved in `Downloads\Cable Drop`, in a new folder for each connection.

## First time: Windows Firewall

Windows may ask whether to allow Cable Drop. Choose **Allow** and tick **Public networks**, because Windows usually treats a direct cable as public. This needs admin approval.

If no prompt appears and the other computer can't connect, an admin can run this in PowerShell after correcting the path:

```powershell
New-NetFirewallRule -DisplayName "Cable Drop" -Direction Inbound -Action Allow -Protocol TCP -Program "C:\Path\To\CableDrop.exe" -RemoteAddress LocalSubnet
```

If someone chose Cancel on an earlier prompt, also delete the "Cable Drop" block rules in Windows Defender Firewall, because a block rule overrides this one.

## If the page won't open

- **The other computer has a fixed network address.** On it, run `ipconfig` and find the Ethernet "IPv4 Address", for example `192.168.1.10`. On your PC, go to Settings > Network & internet > Ethernet > IP assignment > Edit > Manual. Use the same address with a different last number, for example `192.168.1.200`, and the same subnet mask. Leave the gateway blank. Cable Drop will then show **Off**, so choose **Use this network anyway**. Set the address back to Automatic afterward.
- **The browser switches to `https://`.** Type the address again with `http://`.
- **The browser uses a proxy.** The address has to bypass it.

## Good to know

- Close files before sending them. A file locked by another program may not be readable.
- Empty folders and creation dates are not copied. Modified dates are.
- Transfers are not encrypted. Use a direct cable, not a shared network.
- Cable Drop starts by itself only on a direct cable. On any other network it stays **Off** until you choose **Use this network anyway**. Unplugging the cable withdraws that choice.
- Windows treats received files like downloads, so Office may open them in Protected View and programs may show a warning. If you trust a file, right-click it, choose Properties and tick **Unblock**.
- Close Cable Drop when you are done. It accepts connections only while it is open.
- Internet Explorer 11 can send files but not whole folders. Older versions are not supported.
- If the cable drops out, the page keeps trying for about 5 minutes and continues where it stopped.
- If Cable Drop is closed partway through, reopen it and enter the new code on the same page. The unfinished file starts again.

To change the program, edit the files in `src` and run `src\build.cmd`.
