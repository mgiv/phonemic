# Release checklist

Use this after changing Phonemic source, phone assets, or the native camera filter.

- [ ] Quit the running Phonemic process from the tray menu.
- [ ] If the native filter changed, run `powershell -ExecutionPolicy Bypass -File native\build.ps1`.
- [ ] Run `powershell -ExecutionPolicy Bypass -File dashboard\install.ps1`.
- [ ] Confirm `dashboard\dist\Phonemic\Phonemic.exe` and `PhonemicFilter64.dll` exist.
- [ ] Confirm the Start Menu shortcut `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Phonemic.lnk` points to `dashboard\dist\Phonemic\Phonemic.exe`.
- [ ] Launch Phonemic from the Start Menu, not directly from the old build folder.
- [ ] Start the server and verify microphone, rear camera, recording, and clipping.

`install.ps1` refreshes the shortcut on every successful publish. A build copied
to another folder does **not** update the Start Menu by itself.
