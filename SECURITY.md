# Security

## Supported versions

Only the latest release gets fixes while SenseBridge is in preview.

## Reporting a vulnerability

Please report privately through GitHub: **Security → Report a vulnerability** in this repository. Don't open a public
issue. You'll get an answer within a week, and credit in the fix's release notes if you want it.

## What is in scope

- The background process (`SenseBridge.Host`) and its named pipe. The pipe accepts only the current Windows account.
- Files SenseBridge writes: settings, logs, crash reports, diagnostics zips. Personal data in them should be masked.
- Release zips and the build pipeline.

SenseBridge opens no network ports today and makes no network requests. Planned servers for mods and the API will
listen on localhost only.
