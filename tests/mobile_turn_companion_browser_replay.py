#!/usr/bin/env python3
"""Real Chromium replay checks against an externally started Chummer.Play.Web.

Run with the controller's Playwright Python interpreter:
    python tests/mobile_turn_companion_browser_replay.py --base-url http://127.0.0.1:PORT

The host must use disposable browser-state storage and serve this worktree's
mobile-turn-companion.js. No server, build, download, or dependency installer is
started here. Each case supplies a new synthetic loopback grant through the real
PlaySessionGrantPolicy header contract; no existing session or credentials are
used. Request routing only blocks traffic or delays forwarding to the real host.
Missing Chromium, a missing live route, or refused grants fail instead of skip.
"""

from __future__ import annotations

import argparse
import asyncio
import ipaddress
import json
from pathlib import Path
from urllib.parse import parse_qs, urlsplit
from uuid import uuid4


ROOT = Path(__file__).resolve().parents[1]
CLIENT = ROOT / "src/Chummer.Play.Web/wwwroot/mobile-turn-companion.js"
TIMEOUT = 15_000
STATE = """() => {
    const c = window.__chummerPlayActiveClient;
    return c && {sessionId: c.sessionId, deviceId: c.deviceId, role: c.roleName,
        queue: c.localReplayQueue, pending: c.pendingReplayBatch,
        cursor: c.continuityPayload?.projection?.cursor ?? null,
        snapshot: c.queueSnapshot, projection: c.projection, busy: c.networkBusy};
}"""


def loopback_origin(value: str) -> str:
    """Require a literal loopback address, avoiding DNS and remote proxy targets."""
    parsed = urlsplit(value)
    try:
        address = ipaddress.ip_address(parsed.hostname or "")
        port = parsed.port
    except ValueError as error:
        raise argparse.ArgumentTypeError("use a literal loopback HTTP address") from error
    if (parsed.scheme != "http" or not address.is_loopback or port is None
            or parsed.username is not None or parsed.password is not None
            or parsed.path not in ("", "/") or parsed.query or parsed.fragment):
        raise argparse.ArgumentTypeError("expected http://127.0.0.1:PORT or http://[::1]:PORT")
    return value.rstrip("/")


class ReplayCase:
    def __init__(self, browser, base_url: str, *, initial=False, pending=False):
        suffix = uuid4().hex
        self.browser = browser
        self.base_url = base_url
        self.session = "browser-replay-" + suffix
        self.device = "browser-device-" + suffix
        self.initial = initial
        self.pending = pending
        self.observe_seen = asyncio.Event()
        self.observe_release = asyncio.Event()
        self.send_seen = asyncio.Event()
        self.send_release = asyncio.Event()
        self.bodies = []
        self.replies = []
        self.blocked = []
        self.context = None

    async def route(self, route):
        request = route.request
        parsed = urlsplit(request.url)
        if f"{parsed.scheme}://{parsed.netloc}" != self.base_url:
            self.blocked.append(request.url)
            await route.abort("blockedbyclient")
            return
        turn = f"/api/play/turn-companion/{self.session}"
        observe = f"/api/play/observe/{self.session}"
        if parsed.path.startswith("/api/play"):
            allowed = {turn, turn + "/queue-status", turn + "/replay", observe}
            if parsed.path not in allowed:
                self.blocked.append(request.url)
                await route.abort("blockedbyclient")
                return
        if request.method not in ("GET", "HEAD"):
            if request.method != "POST" or parsed.path != turn + "/replay":
                self.blocked.append(request.url)
                await route.abort("blockedbyclient")
                return
            assert parse_qs(parsed.query) == {"role": ["Player"], "deviceId": [self.device]}
            self.bodies.append(request.post_data_json)
            if self.pending and len(self.bodies) == 1:
                self.send_seen.set()
                await self.send_release.wait()
        if self.initial and parsed.path == observe and not self.observe_seen.is_set():
            self.observe_seen.set()
            await self.observe_release.wait()
        await route.continue_()

    async def open(self):
        self.context = await self.browser.new_context(
            viewport={"width": 390, "height": 844},
            is_mobile=True,
            has_touch=True,
            service_workers="block",
            extra_http_headers={
                "X-Chummer-Play-Grant-Id": "browser-grant-" + uuid4().hex,
                "X-Chummer-Play-Grant-Session-Id": self.session,
                "X-Chummer-Play-Grant-Role": "Player",
                "X-Chummer-Play-Grant-Device-Id": self.device,
            },
        )
        await self.context.route("**/*", self.route)
        self.page = await self.context.new_page()
        self.page.set_default_timeout(TIMEOUT)
        self.page.on("response", self.record_response)
        health = await self.context.request.get(
            self.base_url + "/health", timeout=TIMEOUT, max_redirects=0
        )
        assert health.status == 200 and (await health.text()).strip() == "ok", (
            f"required external Chummer.Play.Web /health unavailable: HTTP {health.status}"
        )
        response = await self.page.goto(self.base_url + "/mobile/live", wait_until="domcontentloaded")
        assert response is not None and response.status == 200, (
            "required /mobile/live route unavailable for a synthetic loopback Player grant: "
            f"HTTP {response.status if response else 'no response'}"
        )
        assert urlsplit(self.page.url).path == "/mobile/live", "live route redirected away"
        await self.page.locator('[data-turn-root][data-client-ready="true"]').wait_for()
        root = self.page.locator("[data-turn-root]")
        assert await root.get_attribute("data-session-grant-backed") == "true"
        assert await root.get_attribute("data-session-id") == self.session
        state = await self.state()
        assert (state["sessionId"], state["deviceId"], state["role"]) == (
            self.session, self.device, "Player"
        )
        # A stale built/static host must never provide evidence for pending JS edits.
        served = await self.context.request.get(
            self.base_url + "/mobile-turn-companion.js", max_redirects=0
        )
        assert served.status == 200 and await served.body() == CLIENT.read_bytes(), (
            "host does not serve this worktree's exact pending mobile-turn-companion.js"
        )

    def record_response(self, response):
        if urlsplit(response.url).path == f"/api/play/turn-companion/{self.session}/replay":
            self.replies.append(response)

    async def state(self):
        return await self.page.evaluate(STATE)

    async def observed(self):
        await self.page.wait_for_function("""() => {
            const c = window.__chummerPlayActiveClient;
            return c && !c.networkBusy && c.continuityPayload?.projection?.cursor && c.queueSnapshot;
        }""")
        state = await self.state()
        assert state["cursor"]["session"]["sessionId"] == self.session
        assert state["snapshot"]["pendingEventCount"] == 0, "synthetic session was not empty"
        assert state["projection"]["pendingQueueCount"] == 0
        return state["cursor"]

    async def edit(self, delta=1):
        await self.page.locator(
            f'[data-turn-kind="adjust-metric"][data-metric-id="physical"][data-delta="{delta}"]'
        ).click()

    async def counts(self, local: int, server: int):
        await self.page.wait_for_function("""([local, server]) => {
            const c = window.__chummerPlayActiveClient;
            return c && !c.networkBusy && c.localReplayQueue.length === local
                && c.projection.pendingQueueCount === server;
        }""", arg=[local, server])
        assert await self.page.locator("#turn-local-queue-count").inner_text() == str(local)
        assert await self.page.locator("#turn-server-queue-count").inner_text() == str(server)
        state = await self.state()
        assert state["snapshot"]["pendingEventCount"] == server

    async def replay(self, local: int, server: int):
        before = len(self.bodies)
        await self.page.locator("#turn-replay-local-button").click()
        await self.counts(local, server)
        assert len(self.bodies) == before + 1, "one click must issue exactly one bounded replay"

    async def check_receipts(self, origin: dict, queued: list[dict], sizes: list[int]):
        assert [len(body["identifiedEvents"]) for body in self.bodies] == sizes
        assert len(self.replies) == len(sizes), "missing real replay server response"
        expected = [{"eventId": event["eventId"], "text": event["text"]} for event in queued]
        actual = [event for body in self.bodies for event in body["identifiedEvents"]]
        assert actual == expected, "lost, duplicated, reordered, or rewritten local edit"
        assert len({event["eventId"] for event in actual}) == sum(sizes)
        assert len({body["batchId"] for body in self.bodies}) == len(sizes)
        cursor = origin
        previous = None
        total = 0
        for body, response, size in zip(self.bodies, self.replies, sizes):
            assert set(body) == {"batchId", "identifiedEvents", "originCursor"} | (
                {"continuation"} if previous else set()
            )
            assert body["originCursor"] == cursor
            if previous:
                assert body["continuation"] == {
                    "batchId": previous["batchId"],
                    "snapshotToken": previous["queueSnapshot"]["token"],
                }
            assert response.status == 200, f"real replay failed: HTTP {response.status}"
            payload = await response.json()
            assert payload["accepted"] is True and payload["stale"] is False
            assert payload["retrySafe"] is True
            assert payload["acceptedEventCount"] == size
            assert payload["acknowledgedBatchId"] == body["batchId"]
            assert payload["acknowledgedEventIds"] == [event["eventId"] for event in body["identifiedEvents"]]
            receipt = payload["advanceReceipt"]
            assert receipt["batchId"] == body["batchId"]
            assert receipt["writerScope"] == "Player:" + self.device
            assert receipt["fromCursor"] == cursor
            assert receipt["toCursor"]["session"] == origin["session"], "same scene lineage changed"
            total += size
            assert receipt["toCursor"]["appliedThroughSequence"] == origin["appliedThroughSequence"] + total
            assert payload["pendingQueueCount"] == total
            assert receipt["queueSnapshot"] == payload["queueSnapshot"]
            assert receipt["queueSnapshot"]["pendingEventCount"] == total
            assert receipt["queueSnapshot"]["lastKnownSequence"] == receipt["toCursor"]["appliedThroughSequence"]
            cursor, previous = receipt["toCursor"], receipt
        final = await self.state()
        assert final["queue"] == [] and final["pending"] is None
        assert final["cursor"] == cursor
        # Independent real server read: counts must survive beyond client settlement.
        response = await self.context.request.get(
            self.base_url + f"/api/play/turn-companion/{self.session}/queue-status?role=Player&deviceId={self.device}",
            max_redirects=0,
        )
        assert response.status == 200
        status = await response.json()
        assert status["pendingQueueCount"] == sum(sizes)
        assert status["queueSnapshot"]["pendingEventCount"] == sum(sizes)
        assert status["queueSnapshot"]["lastKnownSequence"] == cursor["appliedThroughSequence"]

    async def close(self):
        self.observe_release.set()
        self.send_release.set()
        if self.context:
            await self.context.close()


async def offline_101(browser, base_url):
    case = ReplayCase(browser, base_url)
    try:
        await case.open()
        origin = await case.observed()
        await case.context.set_offline(True)
        await case.page.wait_for_function("() => navigator.onLine === false")
        for index in range(101):
            await case.edit(1 if index % 2 == 0 else -1)
        state = await case.state()
        queued = state["queue"]
        assert len(queued) == 101 and case.bodies == []
        assert all(event["originCursor"] == origin for event in queued)
        assert [event["text"] for event in queued] == [
            "turn:metric:physical:" + ("+1" if index % 2 == 0 else "-1") for index in range(101)
        ]
        assert await case.page.locator("#turn-replay-local-button").is_disabled()
        await case.context.set_offline(False)
        assert await case.observed() == origin
        await case.replay(1, 100)
        retained = (await case.state())["queue"][0]
        assert retained["eventId"] == queued[-1]["eventId"]
        assert retained["text"] == queued[-1]["text"]
        assert retained["originCursor"] == origin, "captured origin was rewritten"
        assert retained["replayCursor"]["appliedThroughSequence"] == origin["appliedThroughSequence"] + 100
        assert retained["replayCursor"]["session"] == origin["session"]
        await case.page.locator("#turn-local-replay-review summary").click()
        assert retained["eventId"] in await case.page.locator("#turn-local-replay-review pre").inner_text()
        await case.replay(0, 101)
        await case.check_receipts(origin, queued, [100, 1])
        print("PASS: 101 offline UI edits replayed as exactly 100+1, captured origins preserved")
    finally:
        await case.close()


async def edit_during_send(browser, base_url):
    case = ReplayCase(browser, base_url, pending=True)
    try:
        await case.open()
        origin = await case.observed()
        await case.edit()
        first = (await case.state())["queue"][0]
        await case.page.locator("#turn-replay-local-button").click()
        await asyncio.wait_for(case.send_seen.wait(), TIMEOUT / 1000)
        assert (await case.state())["busy"] is True
        assert case.replies == [], "held send already received a server response"
        frozen = json.dumps(case.bodies[0], sort_keys=True)
        await case.edit()
        queued = (await case.state())["queue"]
        assert len(queued) == 2 and queued[0] == first
        assert queued[1]["originCursor"] == origin
        assert case.bodies[0]["identifiedEvents"] == [{"eventId": first["eventId"], "text": first["text"]}]
        assert json.dumps(case.bodies[0], sort_keys=True) == frozen
        case.send_release.set()
        await case.counts(1, 1)
        retained = (await case.state())["queue"][0]
        assert retained["eventId"] == queued[1]["eventId"]
        assert retained["text"] == queued[1]["text"] and retained["originCursor"] == origin
        assert retained["replayCursor"]["session"] == origin["session"]
        await case.replay(0, 2)
        await case.check_receipts(origin, queued, [1, 1])
        print("PASS: same-scene UI edit during pending send retained identity/origin and replayed once")
    finally:
        await case.close()


async def initial_observation(browser, base_url):
    case = ReplayCase(browser, base_url, initial=True)
    try:
        await case.open()
        await asyncio.wait_for(case.observe_seen.wait(), TIMEOUT / 1000)
        before = await case.state()
        assert before["cursor"] is None and before["queue"] == []
        await case.edit()
        after = await case.state()
        assert after["projection"] == before["projection"] and after["queue"] == []
        assert "initial session observation" in await case.page.locator("#turn-status-message").inner_text()
        assert case.bodies == []
        case.observe_release.set()
        origin = await case.observed()
        await case.edit()
        queued = (await case.state())["queue"]
        assert len(queued) == 1 and queued[0]["originCursor"] == origin
        await case.replay(0, 1)
        await case.check_receipts(origin, queued, [1])
        print("PASS: tap before initial observation made no edit; subsequent observed edit replayed")
    finally:
        await case.close()


async def run(args):
    try:
        from playwright.async_api import async_playwright
    except ImportError as error:
        raise RuntimeError("Python Playwright is required; use the controller's installed interpreter") from error
    async with async_playwright() as playwright:
        options = {"headless": True, "args": [
            "--disable-background-networking", "--disable-component-update", "--disable-sync", "--no-proxy-server",
        ]}
        if args.chromium_executable:
            options["executable_path"] = args.chromium_executable
        browser = await playwright.chromium.launch(**options)
        try:
            await offline_101(browser, args.base_url)
            await edit_during_send(browser, args.base_url)
            await initial_observation(browser, args.base_url)
        finally:
            await browser.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", required=True, type=loopback_origin)
    parser.add_argument("--chromium-executable", help="existing controller-installed Chromium executable")
    args = parser.parse_args()
    asyncio.run(run(args))


if __name__ == "__main__":
    main()
