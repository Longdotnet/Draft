import asyncio
import os
from concurrent.futures import ThreadPoolExecutor
from uuid import uuid4

import pytest
import psycopg
from cryptography.fernet import Fernet

from dots_bridge.auth import PersonalOAuth
from dots_bridge.bridge import DotsBridge
from dots_bridge.config import Settings
from dots_bridge.errors import BridgeError
from dots_bridge.postgres_state import PostgresState
from test_auth import BASE, CALLBACK, OWNER_KEY, consent, exchange, http, refresh
from test_bridge import Callback, subscription_params


@pytest.fixture
def durable(tmp_path):
    dsn = os.environ.get("NPC_DOT_TEST_POSTGRES_DSN")
    if not dsn:
        pytest.skip("Requires isolated PostgreSQL test database")
    namespace = "test-" + uuid4().hex
    key = Fernet.generate_key().decode()
    settings = Settings(public_base_url=BASE, redirect_uri=CALLBACK, owner_key=OWNER_KEY,
                        api_key="app-" + "b" * 40, storage_key=key,
                        db_path=tmp_path / "never-created.sqlite3",
                        allow_indefinite_subscriptions=True)
    states = []
    def reopen():
        state = PostgresState(dsn, namespace, key)
        states.append(state)
        return state
    yield settings, reopen, dsn, namespace
    for state in states:
        state.close()
    with psycopg.connect(dsn) as pg:
        pg.execute("DELETE FROM npc_dot_bridge_state WHERE namespace=%s", (namespace,))


def test_postgres_oauth_code_grant_rotation_and_revocation_survive_reopen(durable):
    settings, reopen, dsn, namespace = durable
    def provider():
        return PersonalOAuth(db_path=settings.db_path, public_base_url=BASE,
                             owner_key=OWNER_KEY, redirect_uri=CALLBACK, state=reopen())
    with http(provider()) as client:
        code = consent(client)
    auth = provider()
    with http(auth) as client:
        tokens = exchange(client, code).json()
        assert tokens["access_token"]
        assert exchange(client, code).json()["error"] == "invalid_grant"
    auth = provider()
    with http(auth) as client:
        assert asyncio.run(auth.verify_token(tokens["access_token"])) is not None
        rotated = refresh(client, tokens["refresh_token"]).json()
        assert rotated["access_token"] != tokens["access_token"]
        assert client.post("/revoke", data={"client_id": "dots-bridge",
                          "token": rotated["access_token"]}).status_code == 200
        assert asyncio.run(provider().verify_token(rotated["access_token"])) is None
    assert not settings.db_path.exists()
    with psycopg.connect(dsn) as pg:
        image = bytes(pg.execute("SELECT image FROM npc_dot_bridge_state WHERE namespace=%s",
                                 (namespace,)).fetchone()[0])
    assert b"SQLite format" not in image and OWNER_KEY.encode() not in image
    assert tokens["access_token"].encode() not in image


async def test_postgres_subscription_request_reply_and_revoke_after_restart(durable):
    settings, reopen, _, _ = durable
    callback = Callback()
    first = DotsBridge(settings, webhook_post=callback, state=reopen())
    params = {**subscription_params(channel="npc-personal"), "ttlMs": None}
    result = await first.subscribe(params, first.owner_user_id)
    assert result["refreshBefore"] is None
    await first.close()
    second = DotsBridge(settings, webhook_post=callback, state=reopen())
    assert (await second.list_subscriptions())[0]["expires_at"] is None
    msg = await second.send_message("test", channel="npc-personal", idempotency_key="ping-1")
    assert (await second.send_message("test", channel="npc-personal", idempotency_key="ping-1"))["request_id"] == msg["request_id"]
    assert await second.process_next()
    assert (await second.get_message(msg["request_id"]))["delivery_status"] == "accepted"
    await second.close()
    third = DotsBridge(settings, webhook_post=callback, state=reopen())
    assert (await third.get_message(msg["request_id"]))["delivery_status"] == "accepted"
    await third.report_progress(msg["request_id"], "working", idempotency_key="progress-1")
    await third.reply_to_app(msg["request_id"], "PONG NPC")
    await third.close()
    third = DotsBridge(settings, webhook_post=callback, state=reopen())
    assert (await third.get_message(msg["request_id"]))["reply"] == "PONG NPC"
    await third.unsubscribe(params, third.owner_user_id)
    assert await third.list_subscriptions() == []
    with pytest.raises(BridgeError):
        await third.send_message("late", channel="npc-personal")
    await third.close()


def test_postgres_concurrent_transactions_and_failed_write_rollback(durable):
    _, reopen, _, _ = durable
    a, b = reopen(), reopen()
    a.execute(lambda db: db.execute("CREATE TABLE counter (value INTEGER NOT NULL)"))
    a.execute(lambda db: db.execute("INSERT INTO counter VALUES (0)"))
    def increment(state):
        def op(db):
            db.execute("BEGIN IMMEDIATE")
            value = db.execute("SELECT value FROM counter").fetchone()[0]
            db.execute("UPDATE counter SET value=?", (value + 1,))
        state.execute(op)
    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(increment, [a, b] * 8))
    assert a.execute(lambda db: db.execute("SELECT value FROM counter").fetchone()[0]) == 16
    def fail(db):
        db.execute("UPDATE counter SET value=999")
        raise RuntimeError("rollback")
    with pytest.raises(RuntimeError):
        b.execute(fail)
    assert reopen().execute(lambda db: db.execute("SELECT value FROM counter").fetchone()[0]) == 16
