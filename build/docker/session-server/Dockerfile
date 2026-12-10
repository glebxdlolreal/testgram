# Vendor session-server (1.49.237.1209) with binary patches for UserOnlyHandlers
# (payments.botCancelStarsSubscription, payments.getUniqueStarGift); see patch-user-only-handlers.py.
ARG VENDOR_IMAGE=mytelegram/mytelegram-session-server:1.49.237.1209
FROM ${VENDOR_IMAGE} AS vendor

FROM python:3-alpine AS patch
COPY --from=vendor /app/MyTelegram.SessionServer /work/MyTelegram.SessionServer
COPY patch-user-only-handlers.py /work/patch.py
RUN python3 /work/patch.py /work/MyTelegram.SessionServer

FROM ${VENDOR_IMAGE}
COPY --from=patch /work/MyTelegram.SessionServer /app/MyTelegram.SessionServer
