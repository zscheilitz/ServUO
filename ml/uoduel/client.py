"""Socket client for RlBridge.

The shard is the server and Python is the client, which is the opposite of the
usual gym arrangement and is deliberate: the simulation owns the world and the
episode boundaries, so it also owns the listening socket. A trainer that dies can
reconnect to a shard that still has the world loaded, instead of costing a world
reload per traceback.

One exchange per step carries every arena. Actions go back as a bare array
positionally aligned with the observations -- no id matching, because the shard
already knows the order it sent them in.
"""

from __future__ import annotations

import socket
from typing import Any

from .protocol import ACTION_DIM, OBS_DIM, PROTOCOL_VERSION, AgentStep, decode, encode


class BridgeError(RuntimeError):
    pass


class BridgeClient:
    def __init__(self, host: str = "127.0.0.1", port: int = 2595, timeout: float = 120.0,
                 ready: dict[str, Any] | None = None):
        self.host = host
        self.port = port
        self.timeout = timeout
        # Extra fields on the ready message (protocol 15): repertoire_drop,
        # the chance a repertoire flag is off for an agent in a fight, and
        # repertoire, a fixed list of the flags on. The shard keeps them for
        # this client only, so a trainer that draws repertoires leaves an
        # evaluator attaching after it with the full set.
        self.ready = dict(ready or {})
        self._sock: socket.socket | None = None
        self._buf = b""
        self.step_index = 0

    # -- connection --------------------------------------------------------

    def connect(self) -> dict[str, Any]:
        s = socket.create_connection((self.host, self.port), timeout=self.timeout)
        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self._sock = s
        self._buf = b""

        hello = decode(self._readline())

        if hello.get("t") != "hello":
            raise BridgeError(f"expected hello, got {hello!r}")

        # Fail loudly on a mismatch. A shard and a trainer that disagree about the
        # observation layout do not error at runtime -- they just shift every
        # index under the policy and quietly train a worse agent.
        if hello.get("protocol") != PROTOCOL_VERSION:
            raise BridgeError(
                f"protocol mismatch: shard {hello.get('protocol')}, trainer {PROTOCOL_VERSION}"
            )
        if hello.get("obs_dim") != OBS_DIM:
            raise BridgeError(f"obs_dim mismatch: shard {hello.get('obs_dim')}, trainer {OBS_DIM}")
        if hello.get("action_dim") != ACTION_DIM:
            raise BridgeError(
                f"action_dim mismatch: shard {hello.get('action_dim')}, trainer {ACTION_DIM}"
            )

        self._send({"t": "ready", "protocol": PROTOCOL_VERSION, **self.ready})
        return hello

    def close(self) -> None:
        if self._sock is not None:
            try:
                self._sock.close()
            finally:
                self._sock = None

    def __enter__(self) -> "BridgeClient":
        self.connect()
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()

    # -- the step ----------------------------------------------------------

    def recv(self) -> list[AgentStep]:
        """Block until the shard offers a step. Returns one entry per live agent."""
        msg = decode(self._readline())

        if msg.get("t") != "obs":
            raise BridgeError(f"expected obs, got {msg.get('t')!r}")

        self.step_index = int(msg.get("step", 0))
        out: list[AgentStep] = []

        for a in msg["agents"]:
            step = AgentStep(
                agent_id=str(a["id"]),
                obs=a["obs"],
                mask=[bool(m) for m in a["mask"]],
                reward=float(a.get("reward", 0.0)),
                done=bool(a.get("done", False)),
                # "demo" is present only in demonstration mode and carries the
                # scripted tactic's action index -- the cloning label.
                info={"demo": a["demo"]} if "demo" in a else {},
                role=str(a.get("role", "bot")),
                skill=int(a.get("skill", 10)),
            )
            step.validate()
            out.append(step)

        return out

    def send(self, actions: list[int], intents: list[int] | None = None,
             values: list[float] | None = None) -> None:
        """Actions, and optionally what the policy meant by them: an intent
        index (protocol.INTENTS) and its value estimate, in thousandths so
        the shard's hand parser reads one more integer array and no floats."""
        msg: dict[str, Any] = {"t": "act", "step": self.step_index, "actions": [int(a) for a in actions]}
        if intents is not None:
            msg["intents"] = [int(i) for i in intents]
        if values is not None:
            msg["values"] = [int(round(float(v) * 1000.0)) for v in values]
        self._send(msg)

    # -- framing -----------------------------------------------------------

    def _send(self, payload: dict[str, Any]) -> None:
        if self._sock is None:
            raise BridgeError("not connected")
        self._sock.sendall(encode(payload))

    def _readline(self) -> bytes:
        if self._sock is None:
            raise BridgeError("not connected")

        while b"\n" not in self._buf:
            chunk = self._sock.recv(1 << 16)
            if not chunk:
                raise BridgeError("shard closed the connection")
            self._buf += chunk

        line, self._buf = self._buf.split(b"\n", 1)
        return line
