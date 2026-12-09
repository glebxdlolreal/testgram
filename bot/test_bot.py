"""Unit tests for RabbitMQ URL resolution and automatic IP-change reconnection in bot.py."""
import asyncio
import importlib.util
import os
import subprocess
import unittest
from unittest.mock import patch

_BOT_PATH = os.path.join(os.path.dirname(__file__), "bot.py")
_SPEC = importlib.util.spec_from_file_location("testgram_bot", _BOT_PATH)
bot = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(bot)


class FakeCallbacks:
    def __init__(self):
        self._callbacks = []

    def add(self, cb):
        self._callbacks.append(cb)

    def fire(self, sender, exc=None):
        for cb in list(self._callbacks):
            cb(sender, exc)


class FakeUnderlayChannel:
    def __init__(self):
        self.consumers = {}


class FakeQueue:
    def __init__(self, underlay):
        self._underlay = underlay
        self.bound = []
        self.consumed_callbacks = []

    async def bind(self, exchange, routing_key):
        self.bound.append((exchange, routing_key))

    async def consume(self, callback):
        tag = f"ctag-{len(self.consumed_callbacks) + 1}"
        self._underlay.consumers[tag] = callback
        self.consumed_callbacks.append(callback)
        return tag


class FakeChannel:
    def __init__(self):
        self.close_callbacks = FakeCallbacks()
        self.is_closed = False
        self.qos = None
        self.underlay = FakeUnderlayChannel()
        self.queue = FakeQueue(self.underlay)

    async def set_qos(self, prefetch_count):
        self.qos = prefetch_count

    async def declare_exchange(self, name, exchange_type, durable=True):
        return (name, exchange_type, durable)

    async def declare_queue(self, name, durable=True):
        return self.queue

    async def get_underlay_channel(self):
        if self.is_closed:
            raise RuntimeError("Channel closed")
        return self.underlay

    def simulate_close(self, exc=None):
        self.is_closed = True
        self.close_callbacks.fire(self, exc)


class FakeConnection:
    def __init__(self, url):
        self.url = url
        self.close_callbacks = FakeCallbacks()
        self.connected = asyncio.Event()
        self.connected.set()
        self.is_closed = False
        self.close_count = 0
        self.channel_obj = FakeChannel()

    async def __aenter__(self):
        return self

    async def __aexit__(self, exc_type, exc, tb):
        await self.close()

    async def channel(self):
        return self.channel_obj

    async def close(self):
        self.close_count += 1
        self.is_closed = True
        self.connected.clear()

    def simulate_broker_disconnect(self, exc=None):
        self.connected.clear()
        self.close_callbacks.fire(self, exc)


class RabbitMqUrlTests(unittest.TestCase):
    def setUp(self):
        bot._last_detected_rabbitmq = None

    def test_explicit_url_is_returned_unchanged(self):
        with patch.dict(os.environ, {"RABBITMQ_URL": "amqp://u:p@127.0.0.1:5672/vhost"}, clear=False):
            with patch.object(bot.subprocess, "check_output") as mock_inspect:
                self.assertEqual(bot.get_rabbitmq_url(), "amqp://u:p@127.0.0.1:5672/vhost")
                mock_inspect.assert_not_called()

    def test_auto_detect_picks_first_ip_from_multi_network_container(self):
        with patch.dict(
            os.environ,
            {
                "RABBITMQ_URL": "AUTO",
                "RABBITMQ_CONTAINER": "mytelegram-rabbitmq-1",
                "RABBITMQ_USER": "test",
                "RABBITMQ_PASSWORD": "p@ss:word/1",
            },
            clear=False,
        ):
            with patch.object(bot.subprocess, "check_output", return_value="172.23.0.8 172.18.0.5 \n") as mock_inspect:
                url = bot.get_rabbitmq_url()
                self.assertEqual(url, "amqp://test:p%40ss%3Aword%2F1@172.23.0.8/")
                self.assertEqual(mock_inspect.call_args.kwargs.get("timeout"), bot.DOCKER_INSPECT_TIMEOUT)

    def test_auto_detect_falls_back_to_localhost_when_inspect_fails(self):
        with patch.dict(
            os.environ,
            {
                "RABBITMQ_URL": "AUTO",
                "RABBITMQ_CONTAINER": "mytelegram-rabbitmq-1",
                "RABBITMQ_USER": "test",
                "RABBITMQ_PASSWORD": "secret",
            },
            clear=False,
        ):
            with patch.object(
                bot.subprocess,
                "check_output",
                side_effect=subprocess.CalledProcessError(1, "docker"),
            ):
                self.assertEqual(bot.get_rabbitmq_url(), "amqp://test:secret@localhost/")

    def test_mask_amqp_url_hides_password_without_double_encoding(self):
        self.assertEqual(
            bot.mask_amqp_url("amqp://my%40user:super%40secret@172.23.0.8:5672/?heartbeat=30"),
            "amqp://my%40user:******@172.23.0.8:5672/?heartbeat=30",
        )
        self.assertEqual(
            bot.mask_amqp_url("amqp://172.23.0.8/"),
            "amqp://172.23.0.8/",
        )

    def test_with_connection_params_sets_defaults_and_preserves_overrides(self):
        enriched = bot.with_connection_params("amqp://test:pw@172.23.0.8/")
        self.assertIn("name=testgram-bot", enriched)
        self.assertIn(f"heartbeat={bot.RABBITMQ_HEARTBEAT}", enriched)

        custom = bot.with_connection_params("amqp://test:pw@172.23.0.8/?heartbeat=15&name=custom")
        self.assertIn("heartbeat=15", custom)
        self.assertIn("name=custom", custom)


class ConsumeCodesReconnectTests(unittest.IsolatedAsyncioTestCase):
    async def test_reresolves_ip_after_broker_restart_and_ip_change(self):
        urls = iter([
            "amqp://test:pw@172.23.0.12/",
            "amqp://test:pw@172.23.0.12/",  # transient failure while restarting
            "amqp://test:pw@172.23.0.8/",   # new IP after container restart
        ])
        attempts = []
        second_connected = asyncio.Event()
        first_conn_holder = []

        async def fake_connect(url, timeout=None):
            attempts.append((url, timeout))
            if len(attempts) == 1:
                conn = FakeConnection(url)
                first_conn_holder.append(conn)
                asyncio.get_running_loop().call_soon(
                    conn.simulate_broker_disconnect, ConnectionResetError("broker restarted")
                )
                return conn
            if len(attempts) == 2:
                raise ConnectionRefusedError("old IP refused")
            conn = FakeConnection(url)
            second_connected.set()
            return conn

        task = asyncio.create_task(
            bot.consume_codes(
                url_provider=lambda: next(urls),
                connect_fn=fake_connect,
                reconnect_initial_delay=0.01,
                reconnect_max_delay=0.02,
                watchdog_interval=0.05,
                connect_timeout=5.0,
            )
        )
        try:
            await asyncio.wait_for(second_connected.wait(), timeout=2.0)
            await asyncio.sleep(0.02)
        finally:
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task

        self.assertEqual(len(attempts), 3)
        self.assertIn("@172.23.0.12/", attempts[0][0])
        self.assertIn("@172.23.0.12/", attempts[1][0])
        self.assertIn("@172.23.0.8/", attempts[2][0])
        self.assertEqual(attempts[0][1], 5.0)
        self.assertTrue(first_conn_holder[0].is_closed)

    async def test_reconnects_when_broker_cancels_consumer(self):
        attempts = []
        reconnected = asyncio.Event()

        async def fake_connect(url, timeout=None):
            conn = FakeConnection(url)
            attempts.append(conn)
            if len(attempts) == 1:
                # Simulate broker-side Basic.Cancel removing consumer tag without closing TCP
                def drop_consumer():
                    conn.channel_obj.underlay.consumers.clear()

                asyncio.get_running_loop().call_later(0.02, drop_consumer)
            else:
                reconnected.set()
            return conn

        task = asyncio.create_task(
            bot.consume_codes(
                url_provider=lambda: "amqp://test:pw@172.23.0.8/",
                connect_fn=fake_connect,
                reconnect_initial_delay=0.01,
                reconnect_max_delay=0.02,
                watchdog_interval=0.03,
            )
        )
        try:
            await asyncio.wait_for(reconnected.wait(), timeout=2.0)
        finally:
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task

        self.assertGreaterEqual(len(attempts), 2)
        self.assertTrue(attempts[0].is_closed)

    async def test_reconnects_when_channel_closes(self):
        attempts = []
        reconnected = asyncio.Event()

        async def fake_connect(url, timeout=None):
            conn = FakeConnection(url)
            attempts.append(conn)
            if len(attempts) == 1:
                asyncio.get_running_loop().call_later(
                    0.02, conn.channel_obj.simulate_close, RuntimeError("channel closed")
                )
            else:
                reconnected.set()
            return conn

        task = asyncio.create_task(
            bot.consume_codes(
                url_provider=lambda: "amqp://test:pw@172.23.0.8/",
                connect_fn=fake_connect,
                reconnect_initial_delay=0.01,
                reconnect_max_delay=0.02,
                watchdog_interval=1.0,
            )
        )
        try:
            await asyncio.wait_for(reconnected.wait(), timeout=2.0)
        finally:
            task.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await task

        self.assertGreaterEqual(len(attempts), 2)
        self.assertTrue(attempts[0].is_closed)


if __name__ == "__main__":
    unittest.main()
