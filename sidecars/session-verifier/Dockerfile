FROM python:3.12.16-slim-bookworm@sha256:632b142d1919e68b62ff253ce73cec78dc0ea7ae7809f096f50e36311ac3d0b2

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    CHROME_PATH=/usr/bin/chromium \
    PATH=/app/.venv/bin:$PATH

# Chromium is most of this image. The publishing workflow passes the current month, so releases within one month share
# this layer and people download it once, and a new month brings Debian's current Chromium.
ARG PACKAGES_AS_OF=
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates chromium xvfb tini \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 verifier \
    && useradd --system --uid 10001 --gid verifier --create-home --shell /usr/sbin/nologin verifier

WORKDIR /app
COPY pyproject.toml uv.lock /app/
RUN pip install --no-cache-dir uv==0.11.29 \
    && uv sync --frozen --no-dev --no-editable \
    && pip uninstall -y uv
COPY session_verifier /app/session_verifier
COPY entrypoint.sh /app/entrypoint.sh
USER verifier
EXPOSE 8000
ENTRYPOINT ["/usr/bin/tini", "-g", "--"]
CMD ["sh", "/app/entrypoint.sh"]
