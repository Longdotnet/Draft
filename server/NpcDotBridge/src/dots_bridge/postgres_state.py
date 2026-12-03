"""Bounded durable storage for the low-volume, single-owner NPC pilot.

The existing SQLite transactional contract runs against an in-memory image.
Postgres locks and commits the encrypted image before any result is returned.
No local disk or asynchronous snapshot window is used. This is not intended
for high-volume group traffic; a relational port is required at that scale.
"""
import sqlite3
from contextlib import closing

from cryptography.fernet import Fernet, InvalidToken

from .errors import BridgeError

MAX_IMAGE_BYTES = 8 * 1024 * 1024


class PostgresState:
    def __init__(self, dsn: str, namespace: str, storage_key: str):
        from psycopg_pool import ConnectionPool

        self.namespace = namespace
        self.cipher = Fernet(storage_key.encode())
        self.pool = ConnectionPool(
            dsn, min_size=0, max_size=2, timeout=10,
            kwargs={"connect_timeout": 8}, open=True,
        )
        with self.pool.connection() as pg:
            pg.execute("SELECT pg_advisory_xact_lock(hashtextextended('npc-dot-schema-v1', 0))")
            pg.execute(
                """
                CREATE TABLE IF NOT EXISTS npc_dot_bridge_state (
                    namespace text PRIMARY KEY, image bytea NOT NULL
                )
                """
            )

    def execute(self, operation):
        import psycopg

        try:
            with self.pool.connection() as pg:
                pg.execute("SET LOCAL lock_timeout = '8s'")
                pg.execute("SET LOCAL statement_timeout = '12s'")
                pg.execute(
                    "SELECT pg_advisory_xact_lock(hashtextextended(%s, 0))",
                    ("npc-dot-state:" + self.namespace,),
                )
                row = pg.execute(
                    "SELECT image FROM npc_dot_bridge_state WHERE namespace=%s",
                    (self.namespace,),
                ).fetchone()
                before = self.cipher.decrypt(bytes(row[0])) if row else None
                if before is not None and len(before) > MAX_IMAGE_BYTES:
                    raise BridgeError("state_capacity", "Bridge state capacity exceeded.", 503)
                with closing(sqlite3.connect(":memory:")) as db:
                    db.row_factory = sqlite3.Row
                    if before is not None:
                        db.deserialize(before)
                    db.execute("PRAGMA foreign_keys=ON")
                    with db:
                        result = operation(db)
                    after = db.serialize()
                if len(after) > MAX_IMAGE_BYTES:
                    raise BridgeError("state_capacity", "Bridge state capacity exceeded.", 503)
                if before != after:
                    pg.execute(
                        """INSERT INTO npc_dot_bridge_state(namespace,image) VALUES(%s,%s)
                        ON CONFLICT(namespace) DO UPDATE SET image=excluded.image""",
                        (self.namespace, self.cipher.encrypt(after)),
                    )
            # The pool context commits here, before an OAuth grant, lease or reply
            # becomes observable to callers. A failed commit never returns success.
            return result
        except (psycopg.Error, InvalidToken, sqlite3.Error, OSError):
            raise BridgeError("storage_error", "Bridge durable storage unavailable.", 503) from None

    def close(self):
        self.pool.close()
