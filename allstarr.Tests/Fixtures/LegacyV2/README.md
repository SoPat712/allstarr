# Version 2 compatibility inputs

`docker-compose.yml` and `example.env` preserve the public v2.0.2 release shapes. The example contains placeholders and empty credentials only. Keep these inputs frozen so compatibility checks exercise the old mounts, ports, environment names and health URL.

`tools/tests/v2_image_upgrade.sh` runs only on a disposable CI runner. It starts the public version 2 image and then the current build on the same isolated folders with this compose file unchanged, against a fake media server (`tools/tests/fake_jellyfin.py`). Its `.env` is this example with new fake credentials and playlists; its folders hold synthetic media. Outside names do not resolve inside the container, so it never contacts a music or scrobbling service. It imports the old settings through the dashboard API, returns to version 2 and forward again, and does not start the old optional services or publish an image.
