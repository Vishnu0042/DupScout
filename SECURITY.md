# Security

## Reporting a vulnerability
Please use GitHub's private reporting: **Security** tab → **Report a vulnerability**. Do not open a public issue for a security problem.

This is a one-person project: there is no guaranteed response time.

## Supported versions
Only the latest release receives fixes.

## What matters here
* DupScout reads files that may be hostile (documents, archives, images). Crashes, hangs, unbounded memory use or writing outside the chosen folders while reading a file are all worth reporting.
* Any way to make DupScout delete, overwrite or lose a file is treated as a security problem.
* The release files are not code-signed. Check them against the published SHA-256 sums.
