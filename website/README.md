# testgram.xie.su

Run `python3 website/build.py` from the repository root with Python 3.9 or newer. Use a fresh `website/dist` for each release. The English pages live at the root and the Russian pages under `/lang/ru/`. The illustrations come from the previous site mirror and show Telegram.

For an authorized release, back up the old site directory and nginx virtual host. Replace the entire `/var/www/testgram.xie.su/site` tree with the contents of dist so obsolete localized pages do not remain publicly accessible. Keep the APK and update manifest in the parent directory.

In the HTTPS server block, replace the section from `# Download endpoints` up to (excluding) `access_log` with the contents of `routes.conf`. Preserve the existing theme map, ACME, TLS, APK, update manifest and logs. The old language map is unused. Check the configuration with `nginx -t` before reloading nginx. Verify the Android and Windows files, both languages, the portal FAQ links and the redirect from /dl/macos. To roll back, restore both backups together and recheck the configuration before reloading.
