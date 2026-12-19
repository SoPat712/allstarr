# Version 2 compatibility inputs

`docker-compose.yml` and `example.env` preserve the public v2.0.2 release shapes. The example contains placeholders and empty credentials only. Please keep these inputs frozen, so compatibility checks keep exercising the old mounts, ports, environment names and health URL.

`tools/tests/v2_image_upgrade.sh` runs only on a disposable CI runner. It starts the public version 2 image and then the current build on the same isolated folders with this compose file unchanged, against a fake media server (`tools/tests/fake_jellyfin.py`). Its `.env` is this example with new fake credentials and playlists; its folders hold synthetic media. Outside names do not resolve inside the container, so it never contacts a music or scrobbling service. It imports the old settings through the dashboard API, returns to version 2 and forward again, and does not start the old optional services or publish an image.

After that it adds a `/app/data` mount to the upgraded installation and checks that the start is refused with an explanation, that nothing is written to the new folder, and that the installation starts unchanged once the mount is removed.

It then repeats the upgrade for a Subsonic installation against a fake Subsonic server (`tools/tests/fake_subsonic.py`): start, a music app's ping relayed to the server, dashboard sign-in with the Subsonic account, import, self-restart, a second import that changes nothing, and unchanged version 2 files. The public version 2 image does not start in Subsonic mode, so the folders it would have left are created by the script instead of by running version 2 first.
