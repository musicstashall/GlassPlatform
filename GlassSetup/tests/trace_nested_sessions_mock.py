#!/usr/bin/env python3
"""Portable model checks for nested trace sessions.

This mirrors both native post-order session stacks and the managed
session/API-parent pass, including exact-depth and unambiguous fallbacks.
It is not a Windows C#/WinUI runtime test.
"""
from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class Entry:
    api: str
    hdc: int
    depth: int | None = 0
    thread: int = 1
    hwnd: int = 0
    from_get_dc: bool = False
    from_compat_dc: bool = False


@dataclass
class Session:
    id: int
    opener: int
    thread: int
    hdc: int
    kind: str
    parent: Session | None = None
    closer: int = -1
    depth: int = 0
    has_depth: bool = True
    hwnd: int = 0


@dataclass
class Projection:
    parents: list[int]
    sessions: list[Session]
    opener_for_closer: list[int]
    own_sessions: list[int]
    openers: list[bool]
    closers: list[bool]

    @property
    def pairs(self) -> dict[int, int]:
        return {session.opener: session.closer for session in self.sessions}

    @property
    def unmatched(self) -> set[int]:
        return {i for i, closer in enumerate(self.closers)
                if closer and self.opener_for_closer[i] < 0}

    @property
    def unclosed(self) -> set[int]:
        return {i for i, opener in enumerate(self.openers)
                if opener and self.own_sessions[i] >= 0
                and self.sessions[self.own_sessions[i]].closer < 0}


OPENERS = {
    "user32!BeginPaint": "Paint",
    "user32!GetDC": "GetDc",
    "user32!GetDCEx": "GetDc",
    "gdi32!CreateCompatibleDC": "CompatDc",
}
CLOSERS = {
    "user32!EndPaint": "Paint",
    "user32!ReleaseDC": "GetDc",
    "gdi32!DeleteDC": "CompatDc",
}


def kind(api: str) -> str:
    return OPENERS.get(api) or CLOSERS.get(api) or "None"


def project(entries: list[Entry]) -> Projection:
    """Reconstruct API nesting and DC sessions without reordering the ring."""
    count = len(entries)
    contexts = [-1] * count
    own_sessions = [-1] * count
    openers = [False] * count
    closers = [False] * count
    opener_for_closer = [-1] * count
    exact_hdc = [False] * count
    sessions: list[Session] = []
    by_dc: dict[tuple[int, int, str], list[Session]] = {}
    by_thread: dict[int, list[Session]] = {}

    # Reconstruct the post-order API hierarchy first. It is used as evidence
    # for calls whose HDC is not present in the retained ring, not as a sort.
    api_parents = [-1] * count
    stacks: dict[int, list[int]] = {}
    for i in range(count - 1, -1, -1):
        entry = entries[i]
        if entry.depth is None:
            continue
        stack = stacks.setdefault(entry.thread, [])
        depth = max(0, entry.depth)
        while stack and max(0, entries[stack[-1]].depth or 0) >= depth:
            stack.pop()
        if depth > 0 and stack:
            api_parents[i] = stack[-1]
        stack.append(i)

    def active_list(thread: int) -> list[Session]:
        return by_thread.setdefault(thread, [])

    def remove(session: Session) -> None:
        key = (session.thread, session.hdc, session.kind)
        key_sessions = by_dc.get(key)
        if key_sessions is not None:
            if session in key_sessions:
                key_sessions.remove(session)
            if not key_sessions:
                by_dc.pop(key, None)
        thread_sessions = by_thread.get(session.thread)
        if thread_sessions is not None and session in thread_sessions:
            thread_sessions.remove(session)

    def native_kind_match(entry: Entry, session: Session) -> bool:
        return ((entry.from_compat_dc and session.kind == "CompatDc") or
                (entry.from_get_dc and session.kind == "GetDc"))

    for i, entry in enumerate(entries):
        thread_sessions = active_list(entry.thread)
        entry_kind = kind(entry.api)
        has_depth = entry.depth is not None
        has_native_context = entry.hwnd != 0
        if entry.api in OPENERS and entry.hdc:
            key = (entry.thread, entry.hdc, entry_kind)
            existing = by_dc.get(key, [])
            stale = next((candidate for candidate in reversed(existing)
                          if not has_depth or not candidate.has_depth
                          or candidate.depth == (entry.depth or 0)), None)
            if stale is not None:
                remove(stale)

            # An opener belongs to an active session with the same native
            # owner when there is no post-order API parent. In particular,
            # CreateCompatibleDC belongs to the BeginPaint/GetDC that created
            # it, while a new BeginPaint for another HWND remains a root.
            # Paint/GetDC openers take HWND as their argument and never
            # consume the active session's DC: by factual per-thread
            # sequence they are the next sibling session (e.g. a complete
            # GetDCEx block between calls of an earlier GetDCEx session
            # still holding its DC), not a sub-session. Only a same-kind
            # session with the same HDC (post-order inner/outer pair) is
            # retained as their forward parent.
            parent = None
            if not has_depth or not has_native_context:
                # Legacy records retain the original last-active-session
                # fallback; owner-aware nesting applies only to current records.
                parent = thread_sessions[-1] if thread_sessions else None
            elif has_native_context:
                owned = [candidate for candidate in thread_sessions
                         if candidate.hwnd == entry.hwnd and
                         (entry_kind == "CompatDc" or
                          (candidate.kind == entry_kind
                           and candidate.hdc == entry.hdc))]
                if owned:
                    # Prefer the innermost compatible outer session. Depth is
                    # only a tie breaker; raw insertion order is not invocation
                    # order for post-order openers.
                    parent = max(owned, key=lambda candidate: (
                        1 if candidate.depth <= (entry.depth or 0) else 0,
                        candidate.depth if candidate.has_depth else -1,
                        candidate.id))
            session = Session(
                id=len(sessions), opener=i, thread=entry.thread, hdc=entry.hdc,
                kind=entry_kind, parent=parent, depth=entry.depth or 0,
                has_depth=has_depth, hwnd=entry.hwnd)
            sessions.append(session)
            by_dc.setdefault(key, []).append(session)
            thread_sessions.append(session)
            openers[i] = True
            own_sessions[i] = session.id
            contexts[i] = parent.id if parent is not None else -1
        elif entry.api in CLOSERS:
            closers[i] = True
            key = (entry.thread, entry.hdc, entry_kind)
            candidates = by_dc.get(key, [])
            matched = None
            if entry.hdc and candidates:
                if entry.depth is not None:
                    matched = next((candidate for candidate in reversed(candidates)
                                    if candidate.has_depth and candidate.depth == entry.depth), None)
                if matched is None and len(candidates) == 1 and candidates[0].has_depth:
                    matched = candidates[0]
                if matched is None and (entry.depth is None or
                                        all(not candidate.has_depth for candidate in candidates)):
                    matched = candidates[-1]
            if matched is not None:
                opener_for_closer[i] = matched.opener
                matched.closer = i
                own_sessions[i] = matched.id
                contexts[i] = matched.parent.id if matched.parent is not None else -1
                remove(matched)
        else:
            # Legacy records keep the established last-HDC/outer-session
            # fallback. Current records use the actual call HDC first.
            if not has_depth or not has_native_context:
                session = None
                if entry.hdc:
                    for candidate in reversed(thread_sessions):
                        if candidate.hdc != entry.hdc:
                            continue
                        if session is None:
                            session = candidate
                        if (entry.depth is not None and candidate.has_depth
                                and candidate.depth == entry.depth):
                            session = candidate
                            break
                elif thread_sessions:
                    session = thread_sessions[-1]
                if session is None and entry.hdc and thread_sessions:
                    session = thread_sessions[0]
                if session is not None:
                    own_sessions[i] = session.id
                    contexts[i] = session.id
                continue

            exact = [candidate for candidate in thread_sessions
                     if entry.hdc and candidate.hdc == entry.hdc]
            if exact:
                # HDC is stronger than the native top-session flag. The flag
                # can describe a stale CompatDC after that DC has been closed;
                # use it only to break ties between sessions with the same HDC.
                def exact_rank(candidate: Session) -> tuple[int, int, int, int]:
                    depth_match = int(entry.depth is not None and candidate.has_depth
                                      and candidate.depth == entry.depth)
                    owner_match = int(entry.hwnd != 0 and candidate.hwnd == entry.hwnd)
                    kind_match = int(native_kind_match(entry, candidate))
                    return depth_match, owner_match, kind_match, candidate.id

                session = max(exact, key=exact_rank)
                exact_hdc[i] = True
            else:
                # No retained opener has this HDC. Keep a conservative active
                # session fallback for now; the API-parent pass below can replace
                # it when the ring starts in the middle of a session.
                session = None
                best_score = -1000000
                for candidate in thread_sessions:
                    score = 0
                    if entry.hwnd and candidate.hwnd:
                        score += 4 if candidate.hwnd == entry.hwnd else -6
                    if native_kind_match(entry, candidate):
                        score += 6
                    if (entry.depth is not None and candidate.has_depth
                            and candidate.depth == entry.depth):
                        score += 2
                    if score >= best_score:
                        best_score = score
                        session = candidate
            if session is not None:
                own_sessions[i] = session.id
                contexts[i] = session.id

    def resolved_session(index: int, seen: set[int] | None = None) -> int:
        """Resolve a row's session through its post-order API ancestors."""
        if index < 0:
            return -1
        seen = set() if seen is None else seen
        if index in seen:
            return -1
        seen.add(index)
        if not (not openers[index] and not closers[index] and not exact_hdc[index]
                and entries[index].depth is not None and entries[index].hwnd != 0):
            return own_sessions[index]
        parent_session = resolved_session(api_parents[index], seen)
        if parent_session >= 0:
            return parent_session
        return own_sessions[index]

    # A call with an unknown HDC can still belong to the session represented by
    # its API parent (for example, the opening BeginPaint occurs later in a
    # post-order ring) when no active session was selected above. A
    # forward-selected session is replaced only on an exact HDC match with
    # the API parent: the next depth-0 sibling must not steal a DC-less call
    # from the session selected by its native hints.
    for i, entry in enumerate(entries):
        if (not openers[i] and not closers[i] and not exact_hdc[i]
                and entry.depth is not None and entry.hwnd != 0
                and api_parents[i] >= 0):
            parent_session = resolved_session(api_parents[i])
            api_parent_hdc_match = (parent_session >= 0 and entry.hdc != 0
                                    and entry.hdc == entries[api_parents[i]].hdc)
            if parent_session >= 0 and (own_sessions[i] < 0 or api_parent_hdc_match):
                own_sessions[i] = parent_session
                contexts[i] = parent_session

    parents = [-2] * count

    def creates_cycle(node: int, parent: int) -> bool:
        if parent < 0:
            return False
        seen: set[int] = set()
        current = parent
        while current >= 0:
            if current == node or current in seen:
                return True
            seen.add(current)
            next_parent = parents[current]
            current = -1 if next_parent == -2 else next_parent
        return False

    for i in range(count):
        entry = entries[i]
        parent = -1
        has_depth = entry.depth is not None
        has_native_context = entry.hwnd != 0
        candidate = api_parents[i]
        context = contexts[i]
        matched_closer = (sessions[own_sessions[i]].closer
                          if openers[i] and own_sessions[i] >= 0 else -1)
        valid_api = (candidate >= 0 and candidate != matched_closer
                     and entries[candidate].thread == entry.thread)
        if closers[i] and opener_for_closer[i] >= 0:
            parent = opener_for_closer[i]
        elif closers[i]:
            parent = -1
        elif not has_depth or not has_native_context:
            if (valid_api and (has_depth or context < 0
                               or contexts[candidate] == context)):
                parent = candidate
            elif own_sessions[i] >= 0:
                if openers[i] and contexts[i] >= 0:
                    parent = sessions[contexts[i]].opener
                elif not openers[i]:
                    parent = sessions[own_sessions[i]].opener
        elif openers[i]:
            # An opener belongs to its forward-selected parent session, not
            # automatically to its post-order API parent: the reverse depth
            # stack grafts every depth>=1 block onto the next depth-0 record,
            # so an independent GetDCEx/ReleaseDC session preceding a later
            # BeginPaint record (different HDC, already closed) would land
            # inside the BeginPaint session. Keep the API parent only with
            # positive evidence of true post-order nesting: it resolves to
            # the opener's parent session, the forward pass recorded it as a
            # child of this opener, or it is an opener with the same
            # HDC and kind. The cycle guard below roots the outer opener
            # when the API parent already claims this opener as its parent.
            own_session = sessions[own_sessions[i]] if own_sessions[i] >= 0 else None
            candidate_session = resolved_session(candidate) if valid_api else -1
            candidate_info = (sessions[candidate_session]
                              if candidate_session >= 0 else None)
            use_api_parent = bool(valid_api and own_session is not None and (
                candidate_session == contexts[i]
                or (candidate_info is not None
                    and candidate_info.parent is own_session)
                or (candidate_info is not None
                    and candidate_info.opener == candidate
                    and candidate_info.hdc == entry.hdc
                    and candidate_info.kind == kind(entry.api))))
            if use_api_parent:
                parent = candidate
            elif own_session is not None and own_session.parent is not None:
                parent = own_session.parent.opener
        elif own_sessions[i] >= 0:
            # Ordinary calls stay in the session selected by their HDC. An API
            # parent is retained only when it represents that same session;
            # otherwise it would pull a memory-DC call into an outer Paint branch.
            candidate_session = resolved_session(candidate) if valid_api else -1
            if valid_api and candidate_session == own_sessions[i]:
                parent = candidate
            else:
                parent = sessions[own_sessions[i]].opener
        elif valid_api:
            parent = candidate
        if parent == i or creates_cycle(i, parent):
            parent = -1
            if closers[i] and opener_for_closer[i] >= 0:
                parent = parents[opener_for_closer[i]]
            elif (own_sessions[i] >= 0 and not (has_depth and has_native_context)
                  and not closers[i]):
                if openers[i] and contexts[i] >= 0:
                    parent = sessions[contexts[i]].opener
                elif not openers[i]:
                    parent = sessions[own_sessions[i]].opener
            if parent == i or parent == -2 or creates_cycle(i, parent):
                parent = -1
        parents[i] = parent

    return Projection(parents, sessions, opener_for_closer,
                      own_sessions, openers, closers)


def effective_session_kinds(entries: list[Entry], projection: Projection) -> list[str]:
    """Mirror BuildTraceLogRow's explicit-root/parent inheritance rules."""
    children: list[list[int]] = [[] for _ in entries]
    roots: list[int] = []
    for i, parent in enumerate(projection.parents):
        if parent >= 0:
            children[parent].append(i)
        else:
            roots.append(i)
    result = ["None"] * len(entries)
    stack = [(root, "None") for root in roots]
    while stack:
        i, inherited = stack.pop()
        explicit = kind(entries[i].api)
        if explicit != "None":
            current = explicit
        elif projection.parents[i] < 0 and projection.own_sessions[i] >= 0:
            current = projection.sessions[projection.own_sessions[i]].kind
        else:
            current = inherited
        result[i] = current
        stack.extend((child, current) for child in children[i])
    return result


@dataclass
class NativeSession:
    opener: int
    thread: int
    hdc: int
    kind: str
    depth: int


def native_pairs(entries: list[Entry]) -> tuple[dict[int, int], list[NativeSession]]:
    """Mirror both native post-order session stacks, independently per thread."""
    stacks: dict[int, list[NativeSession]] = {}
    pairs: dict[int, int] = {}
    for i, entry in enumerate(entries):
        entry_kind = kind(entry.api)
        stack = stacks.setdefault(entry.thread, [])
        if entry.api in OPENERS and entry.hdc:
            depth = entry.depth or 0
            # Equal depth/HDC/kind is stale reuse, not a nested opener.
            for index in range(len(stack) - 1, -1, -1):
                candidate = stack[index]
                if (candidate.hdc == entry.hdc and candidate.kind == entry_kind
                        and candidate.depth == depth):
                    stack.pop(index)
                    break
            stack.append(NativeSession(i, entry.thread, entry.hdc, entry_kind, depth))
        elif entry.api in CLOSERS and entry.hdc:
            candidates = [(index, candidate) for index, candidate in enumerate(stack)
                          if candidate.hdc == entry.hdc and candidate.kind == entry_kind]
            matched = next(((index, candidate) for index, candidate in reversed(candidates)
                            if candidate.depth == (entry.depth or 0)), None)
            if matched is None and len(candidates) == 1:
                matched = candidates[0]
            if matched is not None:
                index, session = matched
                pairs[session.opener] = i
                stack.pop(index)
    return pairs, [session for stack in stacks.values() for session in stack]


def ring_snapshot(entries: list[Entry], capacity: int) -> list[Entry]:
    """Return the logical order of a native fixed-size ring snapshot.

    The native head is the next slot and count is the total number of writes.
    Once total exceeds capacity, the oldest logical records have been replaced.
    """
    if capacity <= 0:
        raise ValueError("capacity must be positive")
    ring: list[Entry | None] = [None] * capacity
    for index, entry in enumerate(entries):
        ring[index % capacity] = entry
    total = len(entries)
    count = min(total, capacity)
    first = (total - count) % capacity
    retained = [ring[(first + offset) % capacity] for offset in range(count)]
    assert all(entry is not None for entry in retained)
    return [entry for entry in retained if entry is not None]


def check_valid(name: str, entries: list[Entry], expected: dict[int, int],
                expected_parents: dict[int, int] | None = None) -> None:
    managed = project(entries)
    assert managed.pairs == expected, (name, managed.pairs, expected)
    assert not managed.unmatched, (name, managed.unmatched)
    assert not managed.unclosed, (name, managed.unclosed)
    native, remaining = native_pairs(entries)
    assert native == expected, (name, native, expected)
    assert not remaining, (name, remaining)
    for node, parent in (expected_parents or {}).items():
        assert managed.parents[node] == parent, (name, node, managed.parents[node], parent)


def main() -> None:
    paint = "user32!BeginPaint"
    end_paint = "user32!EndPaint"
    fill = "gdi32!FillRect"
    ext_text = "gdi32!ExtTextOutW"
    compat = "gdi32!CreateCompatibleDC"
    delete = "gdi32!DeleteDC"
    a, b = 0xA, 0xB

    check_valid("normal paint pair", [Entry(paint, a), Entry(fill, a), Entry(end_paint, a)],
                {0: 2}, {0: -1, 2: 0})
    check_valid(
        "nested paint with different HDC",
        [Entry(paint, b, 1), Entry(paint, a, 0), Entry(fill, b, 1),
         Entry(end_paint, b, 1), Entry(fill, a, 0), Entry(end_paint, a, 0)],
        {0: 3, 1: 5}, {0: 1, 1: -1, 3: 0, 5: 1})
    check_valid(
        "nested paint with same HDC",
        [Entry(paint, a, 1), Entry(paint, a, 0), Entry(fill, a, 1),
         Entry(end_paint, a, 1), Entry(fill, a, 0), Entry(end_paint, a, 0)],
        {0: 3, 1: 5}, {0: 1, 1: -1, 3: 0, 5: 1})
    check_valid(
        "nested paint closers after outer opener",
        [Entry(paint, a, 1), Entry(paint, a, 0), Entry(end_paint, a, 1),
         Entry(end_paint, a, 0)],
        {0: 2, 1: 3}, {0: 1, 1: -1, 2: 0, 3: 1})
    check_valid(
        "inner paint closes before outer opener",
        [Entry(paint, a, 1), Entry(end_paint, a, 1),
         Entry(paint, a, 0), Entry(end_paint, a, 0)],
        {0: 1, 2: 3}, {0: 2, 2: -1, 1: 0, 3: 2})
    check_valid(
        "outer paint close preserves compat session",
        [Entry(paint, a), Entry(compat, a), Entry(end_paint, a), Entry(delete, a)],
        {0: 2, 1: 3}, {0: -1, 2: 0, 1: 0, 3: 1})
    # PaintTrace now defers ordinary records until after the original call.
    # These are the actual post-order records for ExtTextOutW -> FillRect ->
    # BeginPaint, including calls made while original BeginPaint executes.
    check_valid(
        "calls inside original BeginPaint",
        [Entry(ext_text, a, 2), Entry(fill, a, 1), Entry(paint, a, 0),
         Entry(end_paint, a, 0)],
        {2: 3}, {0: 1, 1: 2, 2: -1, 3: 2})
    # The outer closer can complete before the inner closer. Exact closer
    # depth must not turn the outer EndPaint into the inner session's pair.
    check_valid(
        "nested same HDC with cross closers",
        [Entry(paint, a, 1), Entry(paint, a, 0),
         Entry(end_paint, a, 0), Entry(end_paint, a, 1)],
        {0: 3, 1: 2}, {0: 1, 1: -1, 2: 1, 3: 0})
    # A single active opener is unambiguous even if the closer has another
    # detour depth; multiple candidates without an exact depth are anomalies.
    check_valid("unique cross-depth pair", [Entry(paint, a, 1), Entry(end_paint, a, 0)],
                {0: 1}, {0: -1, 1: 0})
    # Existing Paint/CompatDC sessions must not capture a child of the new
    # BeginPaint merely because that child has an unknown HDC before the
    # opener is recorded. The depth-derived API parent wins for new records.
    existing_sessions = project([
        Entry(paint, a, 0), Entry(compat, 0xB, 0), Entry(fill, 0xC, 1),
        Entry(paint, 0xC, 0), Entry(end_paint, 0xC, 0),
        Entry(delete, 0xB, 0), Entry(end_paint, a, 0)])
    assert existing_sessions.pairs == {0: 6, 1: 5, 3: 4}
    assert existing_sessions.parents[2] == 3, existing_sessions.parents
    # A depth-2 child can use the base HDC while its API parent uses the
    # CompatDC HDC. Session context must not override the real API parent.
    cross_hdc = project([
        Entry(paint, a, 0), Entry(compat, 0xB, 0), Entry("user32!GetStockObject", a, 2),
        Entry("user32!DrawTextExW", 0xB, 1), Entry("uxtheme!DrawThemeText", 0xB, 0),
        Entry(end_paint, a, 0), Entry(delete, 0xB, 0)])
    assert cross_hdc.pairs == {0: 5, 1: 6}
    assert cross_hdc.parents[2] == 3, cross_hdc.parents
    ambiguous = project([Entry(paint, a, 1), Entry(paint, a, 0), Entry(end_paint, a, 2)])
    assert ambiguous.unmatched == {2} and ambiguous.unclosed == {0, 1}
    assert native_pairs([Entry(paint, a, 1), Entry(paint, a, 0), Entry(end_paint, a, 2)])[0] == {}

    unmatched = project([Entry(end_paint, a)])
    assert unmatched.unmatched == {0} and not unmatched.unclosed
    assert native_pairs([Entry(end_paint, a)])[0] == {}
    wrong_kind = project([Entry(paint, a, 0), Entry(delete, a, 0)])
    assert wrong_kind.unmatched == {1} and wrong_kind.unclosed == {0}
    assert native_pairs([Entry(paint, a, 0), Entry(delete, a, 0)])[0] == {}

    unclosed = project([Entry(paint, a)])
    assert unclosed.unclosed == {0} and not unclosed.unmatched
    assert unclosed.pairs == {0: -1}
    assert len(native_pairs([Entry(paint, a)])[1]) == 1

    # Legacy records without depth keep stale-opener eviction, rather than
    # being interpreted as nested sessions solely because their HDC matches.
    legacy = project([Entry(paint, a, None), Entry(paint, a, None), Entry(end_paint, a, None)])
    assert legacy.pairs == {0: -1, 1: 2}
    assert legacy.unclosed == {0} and not legacy.unmatched

    # A new outer BeginPaint for window B stays independent of window A's
    # CompatDC. A CompatDC created for B belongs to B's own paint session.
    owner_a, owner_b = 0xA000, 0xB000
    independent_entries = [
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(compat, b, 0, hwnd=owner_a, from_compat_dc=True),
        Entry(end_paint, a, 0, hwnd=owner_a),
        Entry(paint, 0xC, 0, hwnd=owner_b),
        Entry(delete, b, 0, hwnd=owner_a),
        Entry(compat, 0xD, 0, hwnd=owner_b, from_compat_dc=True),
        Entry(end_paint, 0xC, 0, hwnd=owner_b),
        Entry(delete, 0xD, 0, hwnd=owner_b),
    ]
    independent = project(independent_entries)
    assert independent.pairs == {0: 2, 1: 4, 3: 6, 5: 7}
    assert independent.parents[3] == -1 and independent.parents[5] == 3
    assert independent.parents[2] == 0 and independent.parents[4] == 1
    assert independent.parents[6] == 3 and independent.parents[7] == 5
    independent_kinds = effective_session_kinds(independent_entries, independent)
    assert all(independent.parents[s.opener] < 0 or
               independent_kinds[independent.parents[s.opener]] != "CompatDc"
               for s in independent.sessions)

    # Calls keep the session represented by their actual HDC, even when the
    # native top-session flag describes a different CompatDC.
    dc_less_entries = [
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(compat, b, 0, hwnd=owner_a, from_compat_dc=True),
        Entry(fill, a, 0, hwnd=owner_a, from_compat_dc=True),
        Entry(fill, b, 0, hwnd=owner_a, from_compat_dc=True),
        Entry(end_paint, a, 0, hwnd=owner_a),
        Entry(delete, b, 0, hwnd=owner_a),
    ]
    dc_less = project(dc_less_entries)
    assert dc_less.parents[2] == 0 and dc_less.parents[3] == 1
    dc_less_kinds = effective_session_kinds(dc_less_entries, dc_less)
    assert dc_less_kinds[2] == "Paint" and dc_less_kinds[3] == "CompatDc"

    # Depth-one openers keep their forward-selected parent session: a
    # complete GetDCEx session recorded before a later depth-0 BeginPaint
    # is a sibling root, not a child of that BeginPaint, and its CompatDC
    # stays inside the GetDCEx session. Ordinary calls remain in the
    # session represented by their own HDC.
    api_first_entries = [
        Entry("user32!GetDCEx", b, 1, hwnd=owner_a, from_get_dc=True),
        Entry(fill, b, 1, hwnd=owner_a, from_get_dc=True),
        Entry(compat, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry(fill, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry("user32!ReleaseDC", b, 1, hwnd=owner_a),
        Entry(delete, 0xC, 1, hwnd=owner_a),
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(end_paint, a, 0, hwnd=owner_a),
    ]
    api_first = project(api_first_entries)
    assert api_first.parents[0] == -1 and api_first.parents[2] == 0
    assert api_first.parents[1] == 0 and api_first.parents[3] == 2
    api_first_kinds = effective_session_kinds(api_first_entries, api_first)
    assert api_first_kinds[1] == "GetDc" and api_first_kinds[3] == "CompatDc"
    assert api_first_kinds[0] == "GetDc" and api_first_kinds[2] == "CompatDc"

    # Real captures studio91720 / studio16752-target100400 have the same
    # shape: GetDCEx rows 0/18, ReleaseDC rows 61/63, and BeginPaint/
    # EndPaint rows 69/116 (studio91720 ticks: first block 872929015,
    # BeginPaint 872929031). The GetDCEx/ReleaseDC sessions are complete,
    # use their own returned HDCs, and close before the BeginPaint record,
    # so they are independent roots preceding the BeginPaint session. The
    # second GetDCEx likewise runs as a complete block between calls of
    # the first GetDCEx session (whose DC is merely still held until its
    # later ReleaseDC): by factual per-thread sequence the HWND-arg
    # Paint/GetDC sessions are siblings, while the CompatDC created from
    # the second GetDCEx DC stays nested inside it.
    # The reverse depth stack alone would graft the whole depth>=1 block
    # onto BeginPaint merely because it is the next depth-0 record.
    nested_get_dc_entries = [
        Entry("user32!GetDCEx", a, 1, hwnd=owner_a, from_get_dc=True),
        Entry(fill, a, 1, hwnd=owner_a, from_get_dc=True),
        Entry("user32!GetDCEx", b, 1, hwnd=owner_a, from_get_dc=True),
        Entry(fill, b, 1, hwnd=owner_a, from_get_dc=True),
        Entry(compat, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry(fill, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry(delete, 0xC, 1, hwnd=owner_a),
        Entry("user32!ReleaseDC", b, 1, hwnd=owner_a),
        Entry("user32!ReleaseDC", a, 1, hwnd=owner_a),
        Entry(paint, 0xD, 0, hwnd=owner_a),
        Entry(fill, 0xD, 0, hwnd=owner_a),
        Entry(end_paint, 0xD, 0, hwnd=owner_a),
    ]
    nested_get_dc = project(nested_get_dc_entries)
    assert nested_get_dc.pairs == {0: 8, 2: 7, 4: 6, 9: 11}
    assert nested_get_dc.parents == [-1, 0, -1, 2, 2, 4, 4, 2, 0, -1, 9, 9]
    assert not nested_get_dc.unmatched and not nested_get_dc.unclosed
    native, remaining = native_pairs(nested_get_dc_entries)
    assert native == nested_get_dc.pairs and not remaining

    # Supplied studio16752 capture shape: the depth-1 GetDCEx/GetDCEx/
    # CompatDC block closes before the depth-0 BeginPaint record, calls
    # using the future BeginPaint HDC precede that record, and a DC-less
    # compat-flagged call sits between memDC calls. The GetDCEx sessions
    # stay roots/nested by their own HDCs, the pre-opener paint-DC call
    # joins the BeginPaint session (exact future HDC match), and the
    # DC-less call stays in the CompatDC session selected by its hints.
    # The second GetDCEx is a sibling root by sequence, not a child of
    # the first GetDCEx session that still holds its DC.
    supplied_entries = [
        Entry("user32!GetDCEx", a, 1, hwnd=owner_a, from_get_dc=True),
        Entry(fill, a, 1, hwnd=owner_a, from_get_dc=True),
        Entry("user32!GetDCEx", b, 1, hwnd=owner_a, from_get_dc=True),
        Entry(compat, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry(fill, 0xC, 1, hwnd=owner_a, from_compat_dc=True),
        Entry("user32!GetSysColorBrush", 0xDEAD, 1, hwnd=owner_a,
              from_compat_dc=True),
        Entry(delete, 0xC, 1, hwnd=owner_a),
        Entry("user32!ReleaseDC", b, 1, hwnd=owner_a),
        Entry("user32!ReleaseDC", a, 1, hwnd=owner_a),
        Entry(fill, 0xD, 1, hwnd=owner_a),
        Entry(paint, 0xD, 0, hwnd=owner_a),
        Entry(fill, 0xD, 0, hwnd=owner_a),
        Entry(end_paint, 0xD, 0, hwnd=owner_a),
    ]
    supplied = project(supplied_entries)
    assert supplied.pairs == {0: 8, 2: 7, 3: 6, 10: 12}
    assert supplied.parents == [-1, 0, -1, 2, 3, 3, 3, 2, 0, 10, -1, 10, 10]
    assert supplied.own_sessions[5] == 2 and supplied.own_sessions[9] == 3
    assert not supplied.unmatched and not supplied.unclosed

    # The ring can start before a post-order opener. An unknown HDC then uses
    # the session represented by the later API parent, not a stale native flag.
    unknown_hdc_entries = [
        Entry(fill, 0xDEAD, 1, hwnd=owner_a, from_compat_dc=True),
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(end_paint, a, 0, hwnd=owner_a),
    ]
    unknown_hdc = project(unknown_hdc_entries)
    assert unknown_hdc.pairs == {1: 2}
    assert unknown_hdc.parents == [1, -1, 1]
    assert effective_session_kinds(unknown_hdc_entries, unknown_hdc) == ["Paint"] * 3

    # A newer paint session does not invalidate an older CompatDC. A call using
    # the old memory DC remains in that branch until its own DeleteDC, while a
    # new paint-DC call stays in the new BeginPaint branch.
    cross_paint_entries = [
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(compat, b, 0, hwnd=owner_a, from_compat_dc=True),
        Entry(end_paint, a, 0, hwnd=owner_a),
        Entry(paint, 0xC, 0, hwnd=owner_b),
        Entry(fill, b, 0, hwnd=owner_a),
        Entry(delete, b, 0, hwnd=owner_a),
        Entry(end_paint, 0xC, 0, hwnd=owner_b),
    ]
    cross_paint = project(cross_paint_entries)
    assert cross_paint.pairs == {0: 2, 1: 5, 3: 6}
    assert cross_paint.parents == [-1, 0, 0, -1, 1, 1, 3]
    assert effective_session_kinds(cross_paint_entries, cross_paint) == [
        "Paint", "CompatDc", "Paint", "Paint", "CompatDc", "CompatDc", "Paint"]
    native, remaining = native_pairs(cross_paint_entries)
    assert native == cross_paint.pairs and not remaining

    # When nested sessions share an HDC, exact call depth wins before owner or
    # native-kind hints. This is the managed equivalent of the native stack rule.
    same_hdc_entries = [
        Entry(paint, a, 0, hwnd=owner_a),
        Entry(paint, a, 1, hwnd=owner_b),
        Entry(fill, a, 1, hwnd=owner_b),
        Entry(end_paint, a, 1, hwnd=owner_b),
        Entry(end_paint, a, 0, hwnd=owner_a),
    ]
    same_hdc = project(same_hdc_entries)
    assert same_hdc.pairs == {0: 4, 1: 3}
    assert same_hdc.own_sessions[2] == 1
    native, remaining = native_pairs(same_hdc_entries)
    assert native == same_hdc.pairs and not remaining

    # Reproduce the supplied 3085-write capture shape. The old 512-slot ring
    # starts at original row 2573, immediately after the opening BeginPaint at
    # row 2572. Its first retained session therefore has 14 calls and an
    # EndPaint at retained row 14, but no opener. The 16384-slot ring retains
    # that opener and the existing native/managed projections pair it.
    trace = [Entry(fill, a, 1) for _ in range(2572)]
    trace += [Entry(paint, a, 0)] + [Entry(fill, a, 1) for _ in range(14)]
    trace += [Entry(end_paint, a, 0)]
    for _ in range(165):
        trace += [Entry(paint, a, 0), Entry(fill, a, 1), Entry(end_paint, a, 0)]
    trace += [Entry(paint, a, 0), Entry(end_paint, a, 0)]
    assert len(trace) == 3085 and trace[2572].api == paint
    assert trace[2587].api == end_paint

    old_snapshot = ring_snapshot(trace, 512)
    assert len(old_snapshot) == 512 and old_snapshot[0].api == fill
    assert old_snapshot[14].api == end_paint
    old_projection = project(old_snapshot)
    assert old_projection.unmatched == {14} and not old_projection.unclosed

    full_snapshot = ring_snapshot(trace, 16384)
    assert len(full_snapshot) == 3085 and full_snapshot[2572].api == paint
    full_projection = project(full_snapshot)
    assert full_projection.pairs[2572] == 2587
    assert not full_projection.unmatched and not full_projection.unclosed
    native, remaining = native_pairs(full_snapshot)
    assert native == full_projection.pairs and not remaining

    # The later 7272-write capture exceeded even the 4096-slot ring: its
    # opening BeginPaint was overwritten, leaving only an unmatched
    # EndPaint and no reconstructed sessions. The 16384-slot ring retains
    # the whole capture and pairs the session again.
    overflow_trace = ([Entry(paint, a, 0)] +
                      [Entry(fill, a, 1) for _ in range(7270)] +
                      [Entry(end_paint, a, 0)])
    assert len(overflow_trace) == 7272 and overflow_trace[0].api == paint
    truncated_snapshot = ring_snapshot(overflow_trace, 4096)
    assert len(truncated_snapshot) == 4096
    assert truncated_snapshot[0].api == fill
    assert truncated_snapshot[-1].api == end_paint
    truncated_projection = project(truncated_snapshot)
    assert not truncated_projection.pairs
    assert truncated_projection.unmatched == {4095}
    overflow_snapshot = ring_snapshot(overflow_trace, 16384)
    assert len(overflow_snapshot) == 7272 and overflow_snapshot[0].api == paint
    overflow_projection = project(overflow_snapshot)
    assert overflow_projection.pairs == {0: 7271}
    assert not overflow_projection.unmatched and not overflow_projection.unclosed
    native, remaining = native_pairs(overflow_snapshot)
    assert native == overflow_projection.pairs and not remaining

    print("PASS: nested sessions, owner/API hierarchy, session backgrounds, "
          "legacy/ring-overflow regression model")


if __name__ == "__main__":
    main()
