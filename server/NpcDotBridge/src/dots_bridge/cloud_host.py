"""Render loopback sidecar. No config files or data are written to the image."""
import os
import logging
import asyncio
import time
from contextlib import asynccontextmanager
from pathlib import Path

import uvicorn

from .app import create_app
from .bridge import DotsBridge
from .config import Settings
from .poll_action import local_poll_action
from .group_action import local_group_action
from .postgres_state import PostgresState


def runtime_config():
    # Secrets enter from service environment, never command arguments or git.
    profile = os.environ.get("NPC_DOT_PROFILE", "personal")
    group = profile in {"group", "group-inplace"}
    standalone = profile == "group"
    if profile not in {"personal", "group", "group-inplace"}:
        raise ValueError("Unknown NPC Dot profile")
    prefix = "NPC_GROUP_DOT_" if standalone else "NPC_DOT_"
    settings = Settings(
        public_base_url=os.environ[prefix + "PUBLIC_ORIGIN"],
        redirect_uri=os.environ.get(prefix + "REDIRECT_URI") or None,
        client_id="npc-group-bridge" if standalone else "dots-bridge",
        owner_user_id="group-owner" if standalone else "owner",
        owner_key=os.environ[prefix + "OWNER_KEY"],
        api_key=os.environ[prefix + "API_KEY"],
        storage_key=os.environ[prefix + "STORAGE_KEY"],
        db_path=Path("/tmp/npc-dot-state/unused.sqlite3"),
        host="0.0.0.0" if standalone else "127.0.0.1",
        port=int(os.environ.get("PORT", "8765")) if standalone else 8765,
        allow_indefinite_subscriptions=True,
        worker_interval_seconds=5.0,
        group_only=group,
        group_delivery_workers=int(os.environ.get(prefix + "GROUP_DELIVERY_WORKERS", "4")),
    )
    namespace = {"personal": "npc-personal-v1", "group": "npc-group-v1",
                 "group-inplace": "npc-group-inplace-v1"}[profile]
    return settings, namespace, os.environ[prefix + "POSTGRES_DSN"]


def main():
    settings, namespace, dsn = runtime_config()
    state = PostgresState(dsn, namespace, settings.storage_key)
    try:
        action_key = os.environ.get("NPC_DOT_ACTION_KEY")
        action = (local_poll_action(int(os.environ.get("PORT", "8080")), action_key)
                  if namespace == "npc-group-inplace-v1" and action_key else None)
        group_action = (local_group_action(int(os.environ.get("PORT", "8080")), action_key)
                        if namespace == "npc-group-inplace-v1" and action_key else None)
        bridge = DotsBridge(settings, state=state, poll_action=action, group_action=group_action)
        app = create_app(settings, state=state, bridge=bridge)
        logging.getLogger("dots_bridge.bridge").setLevel(logging.INFO)
        logging.getLogger("dots_bridge.bridge").addHandler(logging.StreamHandler())
        original = app.router.lifespan_context

        async def maintain():
            # This pilot only needs recent responses. Keep OAuth/subscription
            # records intact; prune terminal messages and corresponding receipts.
            while True:
                try:
                    cutoff = time.time() - 7 * 86400
                    def prune(db):
                        db.execute("BEGIN IMMEDIATE")
                        db.execute("DELETE FROM received_messages WHERE request_id IN "
                                   "(SELECT request_id FROM messages WHERE expires_at<? "
                                   "AND delivery_status NOT IN ('queued','delivering'))", (cutoff,))
                        db.execute("DELETE FROM messages WHERE expires_at<? "
                                   "AND delivery_status NOT IN ('queued','delivering')", (cutoff,))
                        db.execute("DELETE FROM received_messages WHERE request_id IS NULL AND received_at<?", (cutoff,))
                        db.commit()
                        db.execute("VACUUM")
                    await asyncio.to_thread(state.execute, prune)
                except Exception:
                    logging.getLogger(__name__).warning("NPC state maintenance unavailable")
                await asyncio.sleep(3600)

        @asynccontextmanager
        async def lifespan(app):
            async with original(app):
                task = asyncio.create_task(maintain())
                try:
                    yield
                finally:
                    task.cancel()
                    await asyncio.gather(task, return_exceptions=True)
        app.router.lifespan_context = lifespan
        uvicorn.run(app, host=settings.host, port=settings.port, access_log=False, log_level="warning")
    finally:
        state.close()


if __name__ == "__main__":
    # Avoid exposing config, OAuth query strings or DSNs in service logs.
    try:
        main()
    except Exception as error:
        logging.getLogger(__name__).error("NPC cloud host startup failed: %s", type(error).__name__)
        raise SystemExit(1) from None
