# Security and privacy

Please do not attach raw `Logs/`, `Reports/`, `install-settings.json` or `monitor-status.json` files to a public issue without reviewing and redacting them first. Diagnostic output may include process names, timestamps, device paths, endpoint identifiers and Windows event XML.

The monitor intentionally requests HID `GENERIC_READ` with `FILE_SHARE_READ | FILE_SHARE_WRITE` and does not send output or feature reports. It does not open a microphone recording stream and does not perform automatic repair actions.

For a security report, use GitHub's private vulnerability reporting feature when available rather than opening a public issue with sensitive evidence.
