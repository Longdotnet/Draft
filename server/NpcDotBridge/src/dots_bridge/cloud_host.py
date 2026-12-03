"""Render loopback sidecar. No config files or data are written to the image."""
import os
import logging
import asyncio
import time
from contextlib import asynccontextmanager
from pathlib import Path

import uvicorn

from .app import create_app
from .config import Settings
from .postgres_state import PostgresState


def main():
    # Secrets enter from service environment, never command arguments or git.
    settings = Settings(
        public_base_url=os.environ["NPC_DOT_PUBLIC_ORIGIN"],
        redirect_uri=os.environ.get("NPC_DOT_REDIRECT_URI") or None,
        client_id="dots-bridge",
        owner_key=os.environ["NPC_DOT_OWNER_KEY"],
        api_key=os.environ["NPC_DOT_API_KEY"],
        storage_key=os.environ["NPC_DOT_STORAGE_KEY"],
        db_path=Path("/tmp/npc-dot-state/unused.sqlite3"),
        host="127.0.0.1",
        port=8765,
        allow_indefinite_subscriptions=True,
        worker_interval_seconds=5.0,
    )
    state = PostgresState(os.environ["NPC_DOT_POSTGRES_DSN"], "npc-personal-v1", settings.storage_key)
    try:
        app = create_app(settings, state=state)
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
