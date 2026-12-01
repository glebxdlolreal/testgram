#!/bin/sh
# Builds mytelegram-session-server-patched from the vendor session-server image
# (see session-server/patch-user-only-handlers.py).
export MYTELEGRAM_SERVER_NAME="mytelegram-session-server-patched"

. ./helper.sh
$BUILD_COMMAND \
--platform $BUILDPLATFORM \
--tag $IMAGE_NAME:$IMAGE_VERSION \
--tag $IMAGE_NAME:latest \
./session-server \
--network=host
