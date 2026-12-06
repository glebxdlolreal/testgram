# Vendor session-server with binary patches for UserOnlyHandlers (botCancelStarsSubscription,
# toggleNoForwards) and legacy messages.toggleNoForwards#b11eafa2; see patch-user-only-handlers.py.
ARG VENDOR_IMAGE=mytelegram/mytelegram-session-server:latest
FROM ${VENDOR_IMAGE} AS vendor

FROM python:3-alpine AS patch
COPY --from=vendor /app/MyTelegram.SessionServer /work/MyTelegram.SessionServer
COPY patch-user-only-handlers.py /work/patch.py
RUN python3 /work/patch.py /work/MyTelegram.SessionServer

FROM ${VENDOR_IMAGE}
COPY --from=patch /work/MyTelegram.SessionServer /app/MyTelegram.SessionServer
