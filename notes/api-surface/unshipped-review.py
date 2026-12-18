"""Render the unshipped public API as a grouped review tree (markdown).

Usage: python notes/api-surface/unshipped-review.py
Writes notes/api-surface/unshipped-review.md (UTF-8) beside this script.

Reads the PublicAPI.Unshipped.txt files that PublicApiAnalyzers maintains, so it shows exactly what would ship.
Boilerplate is dropped so the shape is visible: the Async suffix, the CommandFlags and CancellationToken parameters,
namespaces, and Task wrappers. Where a method does NOT follow those conventions, it is flagged rather than hidden.
"""
import io
import os
import re
import sys
from collections import OrderedDict, defaultdict

ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
SOURCES = [
    ("StackExchange.Redis", "src/StackExchange.Redis/PublicAPI"),
    ("RESPite", "src/RESPite/PublicAPI"),
]

FLAG_MISSING_FLAGS = "no flags"
FLAG_MISSING_CT = "no token"
FLAG_SYNC = "sync"
FLAG_TASK = "Task"
FLAG_NAME = "Async name, not awaitable"
FLAG_NO_ASYNC_NAME = "awaitable, no Async"


# Which targets a group accessor is offered on, by the class that declares it. The implementer lists are not
# in the PublicAPI files, so they are written down here; keep them in step with IRespKeyspaceTarget and
# IRespServerTarget (Contexts/RespSurface.cs).
TARGET_KINDS = OrderedDict([
    ("RespDatabaseExtensions", ("keyspace", "`IRespKeyspaceTarget`: `RespDatabaseContext`, `RespBatch`, `RespTransaction`, "
                                            "and `IDatabase`/`IDatabaseAsync` (so `IBatch`/`ITransaction` too)")),
    ("RespServerExtensions", ("server", "`IRespServerTarget`: `RespServerContext` and `IServer`")),
])


def gh_anchor(heading):
    # GitHub's heading slug: lower-case, drop everything but letters, digits, spaces, '-' and '_', spaces -> '-'
    return re.sub(r"[^\w\- ]", "", heading.lower()).replace(" ", "-")


def group_heading(target, member, kinds, n_methods, n_sigs):
    where_ = f" - {member} on {kinds} targets" if member else ""
    return f"`{target}`{where_} - {n_methods} methods, {n_sigs} signatures"


def read_lines(path):
    if not os.path.exists(path):
        return []
    with io.open(path, encoding="utf-8-sig") as f:
        return [l.rstrip("\r\n") for l in f if l.strip() and not l.startswith("#nullable")]


def split_top(s, sep=","):
    """Split on sep at nesting depth zero (generics and parentheses)."""
    out, depth, cur = [], 0, []
    for ch in s:
        if ch in "<([":
            depth += 1
        elif ch in ">)]":
            depth -= 1
        if ch == sep and depth == 0:
            out.append("".join(cur).strip())
            cur = []
        else:
            cur.append(ch)
    if "".join(cur).strip():
        out.append("".join(cur).strip())
    return out


def matching_paren(s, start):
    depth = 0
    for i in range(start, len(s)):
        if s[i] == "(":
            depth += 1
        elif s[i] == ")":
            depth -= 1
            if depth == 0:
                return i
    raise ValueError(s)


QUAL = re.compile(r"\b(?:[A-Za-z_][A-Za-z0-9_]*\.)+([A-Za-z_][A-Za-z0-9_]*)")


def short_type(t):
    t = t.replace("!", "").strip()
    t = re.sub(r"default\(([^()]*)\)", "default", t)
    t = QUAL.sub(r"\1", t)
    t = re.sub(r"\bReadOnlySpan<", "ROS<", t)
    t = re.sub(r"\bReadOnlyMemory<", "ROM<", t)
    # type names are kept whole: RedisKey stays RedisKey. Dropping the prefix read well until the groups
    # became RedisKeys, RedisStrings, ... - after that, a bare "Key" next to "RedisKeys" was a puzzle
    return t


def unwrap_awaitable(ret):
    """(inner return, kind) where kind is 'ValueTask', 'Task' or None."""
    r = ret.strip()
    if r.startswith("IAsyncEnumerable<") and r.endswith(">"):
        return r, "stream"
    for kind in ("ValueTask", "Task"):
        if r == kind:
            return "void", kind
        if r.startswith(kind + "<") and r.endswith(">"):
            return r[len(kind) + 1:-1], kind
    return r, None


class Param:
    def __init__(self, raw):
        self.raw = raw
        mods = []
        words = raw.split(" ")
        while words and words[0] in ("this", "in", "ref", "out", "params", "scoped", "ref readonly"):
            mods.append(words.pop(0))
        rest = " ".join(words)
        default = None
        if " = " in rest:
            rest, default = rest.split(" = ", 1)
        typ, _, name = rest.rpartition(" ")
        self.mods, self.type, self.name, self.default = mods, typ, name, default
        self.is_this = "this" in mods

    @property
    def is_flags(self):
        return self.type.endswith("CommandFlags") and self.name == "flags"

    @property
    def is_ct(self):
        return self.type.endswith("CancellationToken")

    def render(self):
        t = short_type(self.type)
        mods = [m for m in self.mods if m != "this"]
        # "key" for "RedisKey key": a name that matches its type, ignoring a Redis prefix, stands alone
        core = self.name if t.lower() in (self.name.lower(), "redis" + self.name.lower()) else f"{t} {self.name}"
        if mods:
            core = " ".join(mods) + " " + core
        if self.default is not None:
            d = short_type(self.default)
            d = {"null": "null", "default": "default"}.get(d, d)
            core += f" = {d}"
        return core


class Member:
    def __init__(self, line):
        self.raw = line
        self.experimental = None
        m = re.match(r"^\[([A-Z]+[0-9]+)\]", line)
        if m:
            self.experimental = m.group(1)
            line = line[m.end():]
        self.removed = line.startswith("*REMOVED*")
        if self.removed:
            line = line[len("*REMOVED*"):]
        self.modifiers = []
        while True:
            w = line.split(" ", 1)
            if len(w) == 2 and w[0] in ("static", "virtual", "override", "abstract", "const", "readonly", "sealed", "new"):
                self.modifiers.append(w[0])
                line = w[1]
            else:
                break
        self.ret = None
        if " -> " in line:
            line, self.ret = line.rsplit(" -> ", 1)
        self.params = None
        self.value = None
        if " = " in line and "(" not in line:
            line, self.value = line.split(" = ", 1)
        name_part = line
        if "(" in line and not line.startswith("extension"):
            # find the parameter list: the last top-level (...) - careful with extension<T>(T) blocks
            idx = line.find("(")
            if ".extension<" in line or line.startswith("extension<"):
                # C# 14 extension block member: Type.extension<T>(T).Name.get
                self.extension_block = True
            close = matching_paren(line, idx)
            if close == len(line) - 1:
                name_part = line[:idx]
                self.params = [Param(p) for p in split_top(line[idx + 1:close])]
        self.qname = name_part
        self.extension_block = ".extension<" in name_part


def awaitable_flags(m, name, in_group):
    inner, kind = unwrap_awaitable(short_type(m.ret or ""))
    flags = []
    params = [p for p in (m.params or []) if not p.is_this]
    has_flags = any(p.is_flags for p in params)
    has_ct = any(p.is_ct for p in params)
    is_async = plain(name).endswith("Async")
    if kind is None and is_async:
        flags.append(FLAG_NAME)
    if kind is not None and not is_async:
        flags.append(FLAG_NO_ASYNC_NAME)
    if kind == "Task":
        flags.append(FLAG_TASK)
    if kind == "stream":
        inner = None
    if in_group:
        if kind is None and not is_async:
            flags.append(FLAG_SYNC)
        if not has_flags:
            flags.append(FLAG_MISSING_FLAGS)
        if not has_ct and kind is not None:
            flags.append(FLAG_MISSING_CT)
    elif kind is not None and not has_ct:
        flags.append(FLAG_MISSING_CT)
    if kind in ("stream", "Task"):
        return short_type(m.ret or ""), flags  # only ValueTask is the convention; anything else stays visible
    return inner if kind else short_type(m.ret or ""), flags


def render_signature(m, name):
    params = [p for p in (m.params or []) if not (p.is_this or ((p.is_flags or p.is_ct) and p.default is not None))]
    return "(" + ", ".join(p.render() for p in params) + ")"


def plain(name):
    return name.split("<", 1)[0]


def base_name(name):
    generic = name[len(plain(name)):]
    n = plain(name)
    return (n[:-5] if n.endswith("Async") else n) + generic


def ns_of(t, known_types):
    parts = t.split(".")
    for i in range(1, len(parts) + 1):
        if ".".join(parts[:i]) in known_types:
            return ".".join(parts[:i - 1])
    return ".".join(parts[:-1])


def container_of(m, known_types):
    q = re.sub(r"\.(get|set|init)$", "", m.qname)
    parts = q.split(".")
    for i in range(len(parts) - 1, 0, -1):
        cand = ".".join(parts[:i])
        if cand in known_types:
            return cand
    return ".".join(parts[:-1])


def is_awaitable(m):
    return unwrap_awaitable(short_type(m.ret or ""))[1] is not None


def sync_twins(pairs):
    """Base names that have both an awaitable and a synchronous form: dropping Async would make them look alike."""
    kinds = defaultdict(set)
    for m, name in pairs:
        kinds[plain(base_name(name))].add(is_awaitable(m))
    return {n for n, k in kinds.items() if len(k) == 2}


def ext_rows(entries, target, is_cmd_group, exceptions, where):
    rows = []
    by_name = OrderedDict()
    twins = sync_twins(entries)
    for m, name in sorted(entries, key=lambda e: (base_name(e[1]), e[0].raw)):
        by_name.setdefault(base_name(name), []).append((m, name))
    for bname, overloads in by_name.items():
        for i, (m, name) in enumerate(overloads):
            ret, flags = awaitable_flags(m, name, is_cmd_group)
            sig = render_signature(m, name)
            extra = "  (sync)" if plain(bname) in twins and not is_awaitable(m) else ""
            extra += f"  [{m.experimental}]" if m.experimental else ""
            if flags:
                extra += "  ⚑ " + ", ".join(flags)
                exceptions.append((where, f"{target}.{bname}{sig}", flags))
            rows.append((bname if i == 0 else "", f"{sig} → {ret}{extra}"))
    return by_name, rows


def emit_rows(s, rows):
    width = max(len(r[0]) for r in rows)
    s("```")
    for label, text in rows:
        s(f"{label.ljust(width)} {text}".rstrip())
    s("```")
    s("")


def type_lines(t, ms, tm, exceptions, where):
    tshort = t.rsplit(".", 1)[-1] if tm is None else t
    out = []
    props = OrderedDict()
    enum_values, overrides, rest = [], [], []
    twins = sync_twins([(m, m.qname.rsplit(".", 1)[-1]) for m in ms if m.params is not None])
    for m in ms:
        exp = f"  [{m.experimental}]" if m.experimental else ""
        acc = re.search(r"\.(get|set|init)$", m.qname)
        if acc:
            pname = m.qname[:acc.start()].rsplit(".", 1)[-1]
            e = props.setdefault((pname, "static" in m.modifiers), {"type": None, "acc": [], "exp": exp})
            if acc.group(1) == "get":
                e["type"] = short_type(m.ret)
            e["acc"].append(acc.group(1))
            continue
        if m.value is not None:
            enum_values.append(f"{m.qname.rsplit('.', 1)[-1]}={m.value}{exp}")
            continue
        name = m.qname.rsplit(".", 1)[-1]
        if name.startswith("<"):
            overrides.append("record")  # compiler-generated (<Clone>$): the type is a record
            continue
        if "override" in m.modifiers and plain(name) in ("Equals", "GetHashCode", "ToString", "Dispose", "DisposeAsync"):
            overrides.append(plain(name))
            continue
        if m.params is None:
            rest.append(f"    {name}{exp}")
            continue
        static = "static " if "static" in m.modifiers else ""
        if plain(name) == plain(t.rsplit(".", 1)[-1]):
            rest.append(f"    new{render_signature(m, name)}{exp}")
            continue
        ret, flags = awaitable_flags(m, name, False)
        flag = ("  ⚑ " + ", ".join(flags)) if flags else ""
        if flags:
            exceptions.append((where, f"{t.rsplit('.', 1)[-1]}.{base_name(name)}{render_signature(m, name)}", flags))
        sync = "  (sync)" if plain(base_name(name)) in twins and not is_awaitable(m) else ""
        rest.append(f"    {static}{base_name(name)}{render_signature(m, name)} → {ret}{sync}{exp}{flag}")
    for (pname, static), e in props.items():
        acc = "; ".join(a for a in ("get", "set", "init") if a in e["acc"])
        out.append(f"    {'static ' if static else ''}{pname}: {e['type'] or '?'} {{ {acc} }}{e['exp']}")
    if enum_values:
        out.insert(0, "    = " + ", ".join(enum_values))
    out += rest
    if overrides:
        out.append("    overrides " + ", ".join(sorted(set(overrides))))
    return out


def main():
    out = []
    w = out.append
    w("# v4 unshipped public API, for review")
    w("")
    w("Generated by `notes/api-surface/unshipped-review.py` from the `PublicAPI.Unshipped.txt` files - **do not edit by hand**;")
    w("re-run it (`python notes/api-surface/unshipped-review.py`) after the surface changes. Everything listed here becomes")
    w("permanent at 4.0 GA.")
    w("")
    w("Each package is in three parts: **the command groups** (the v4 surface: `db.Hashes.GetAsync(...)` and friends),")
    w("**changes to the shipped 3.x surface** (members added to types that already shipped, extension members on")
    w("shipped or BCL types, and removals - called out separately because they touch API people already use), and")
    w("**new types** (contexts, protocol, caching, results, ...).")
    w("")
    w("**Conventions dropped from every line** (so the shape is visible): the `Async` suffix, the optional")
    w("`CommandFlags flags` and `CancellationToken cancellationToken` parameters (a *required* one is shown), the `this`")
    w("target (it is the heading), namespaces, `!`, and the `ValueTask<T>` wrapper (`→ T`; `→ void` for a bare")
    w("`ValueTask`). `ROS<T>` is `ReadOnlySpan<T>`, and a parameter whose name matches its type, ignoring a `Redis` prefix,")
    w("shows the name only: `key` is `RedisKey key`, `value` is `RedisValue value`, `when` is `When when`. `[SERnnn]` marks an")
    w("`[Experimental]` member.")
    w("")
    w("**Exceptions are flagged, not hidden** - ⚑ marks a member that breaks a convention:")
    w(f"`{FLAG_MISSING_FLAGS}` (a group command without `CommandFlags`), `{FLAG_MISSING_CT}` (async without a")
    w(f"`CancellationToken`), `{FLAG_SYNC}` (a synchronous member in a command group), `{FLAG_TASK}` (returns `Task`, not")
    w(f"`ValueTask`), `{FLAG_NAME}` / `{FLAG_NO_ASYNC_NAME}` (the name and the return disagree). `IAsyncEnumerable<T>` counts")
    w("as async. Where a name has both forms, the synchronous one is marked `(sync)`.")
    w("")

    exceptions = []
    summary = []
    body = []

    # new types across every package: an extension in one package may target a type that is new in another
    all_new_types = set()
    for _, folder in SOURCES:
        for sub in ("", "net6.0", "net8.0"):
            for l in read_lines(os.path.join(ROOT, folder, sub, "PublicAPI.Unshipped.txt")):
                mm = Member(l)
                if mm.ret is None and mm.params is None and mm.value is None and not mm.removed:
                    all_new_types.add(plain(mm.qname))

    for title, folder in SOURCES:
        lines = []
        for sub in ("", "net6.0", "net8.0"):
            lines += read_lines(os.path.join(ROOT, folder, sub, "PublicAPI.Unshipped.txt"))
        shipped_types = set()
        for sub in ("", "net6.0", "net8.0"):
            for l in read_lines(os.path.join(ROOT, folder, sub, "PublicAPI.Shipped.txt")):
                mm = Member(l)
                if mm.ret is None and mm.params is None and mm.value is None:
                    shipped_types.add(mm.qname)
        members = [Member(l) for l in lines]
        new_types = OrderedDict((m.qname, m) for m in members
                                if m.ret is None and m.params is None and m.value is None and not m.removed)
        known_types = set(new_types) | shipped_types

        # group type -> [(member name, declaring extension class)]: PubSub and Scripts have two doors
        accessors = defaultdict(list)
        for m in members:
            if m.extension_block:
                mm = re.search(r"(?:^|\.)(\w+)\.extension<[^>]*>\([^)]*\)\.([A-Za-z0-9_]+)\.get$", m.qname)
                if mm:
                    accessors[short_type(m.ret)].append((mm.group(2), mm.group(1)))
        group_types = set(accessors)

        def reached(group):
            doors = accessors.get(group, [])
            members_ = sorted({f"`.{name}`" for name, _ in doors})
            kinds = [TARGET_KINDS.get(cls, (cls, ""))[0] for cls in TARGET_KINDS if any(c == cls for _, c in doors)]
            kinds += sorted({cls for _, cls in doors if cls not in TARGET_KINDS})
            return ", ".join(members_), " and ".join(kinds)

        cmd_groups = defaultdict(list)
        generic = []
        new_ext = defaultdict(list)
        shipped_ext = defaultdict(list)
        new_members = defaultdict(list)
        shipped_members = defaultdict(list)
        removed = []
        for m in members:
            if m.removed:
                removed.append(m)
                continue
            if m.extension_block or (m.qname in new_types and m.ret is None and m.params is None):
                continue
            this = next((p for p in (m.params or []) if p.is_this), None)
            name = m.qname.rsplit(".", 1)[-1]
            if this is not None:
                target = short_type(this.type).rstrip("?")
                qtarget = this.type.replace("!", "").rstrip("?")
                if target == "TTarget":
                    if not re.match(r"get_[A-Z]", name):
                        generic.append((m, name))
                elif target in group_types:
                    cmd_groups[target].append((m, name))
                elif plain(qtarget) in all_new_types:
                    new_ext[target].append((m, name))
                else:
                    shipped_ext[target].append((m, name))
                continue
            c = container_of(m, known_types)
            (new_members if c in new_types else shipped_members)[c].append(m)

        sec = []
        s = sec.append
        s(f"## {title}")
        s("")
        n_sigs = 0

        if cmd_groups or generic:
            s("### 1. Command groups")
            s("")
            if accessors:
                s("Each group is a type reached through an extension property on a target:")
                s("")
                for kind, text in TARGET_KINDS.values():
                    s(f"- **{kind} targets** ({text})")
                s("")
                s("| group type | member | reached from | methods | signatures |")
                s("|---|---|---|---|---|")
                rendered = {}
                for target in sorted(cmd_groups):
                    rendered[target] = ext_rows(cmd_groups[target], target, True, exceptions, "group")
                    member, kinds = reached(target)
                    n_m, n_s = len(rendered[target][0]), len(rendered[target][1])
                    anchor = gh_anchor(group_heading(target, member, kinds, n_m, n_s))
                    s(f"| [`{target}`](#{anchor}) | {member} | {kinds} | {n_m} | {n_s} |")
                s("")
            for target in sorted(cmd_groups):
                by_name, rows = rendered[target] if accessors else ext_rows(cmd_groups[target], target, True, exceptions, "group")
                n_sigs += len(rows)
                member, kinds = reached(target)
                s(f"#### {group_heading(target, member, kinds, len(by_name), len(rows))}")
                s("")
                emit_rows(s, rows)
            if generic:
                by_name, rows = ext_rows(generic, "TTarget", False, exceptions, "group")
                n_sigs += len(rows)
                s(f"#### On any target (generic `TTarget`) - {len(by_name)} methods, {len(rows)} signatures")
                s("")
                emit_rows(s, rows)

        if shipped_members or shipped_ext or removed:
            s("### 2. Changes to the shipped (3.x) surface")
            s("")
            s("Not part of the command-group family: these touch types and APIs that already exist, so each one is a")
            s("change existing callers can see.")
            s("")
            if shipped_members:
                s("#### Members added to shipped types")
                s("")
                s("```")
                for t in sorted(shipped_members):
                    s(f"+ {t}")
                    for l in type_lines(t, shipped_members[t], None, exceptions, "shipped"):
                        s(l)
                        n_sigs += 1
                s("```")
                s("")
            if shipped_ext:
                s("#### Extension members on shipped or BCL types")
                s("")
                for target in sorted(shipped_ext):
                    by_name, rows = ext_rows(shipped_ext[target], target, False, exceptions, "shipped")
                    n_sigs += len(rows)
                    s(f"`{target}`:")
                    s("")
                    emit_rows(s, rows)
            if removed:
                s("#### Removed")
                s("")
                for m in removed:
                    s(f"- `{m.raw[len('*REMOVED*'):]}`")
                s("")

        if new_types or new_ext:
            s("### 3. New types")
            s("")
            by_ns = defaultdict(list)
            for t in set(new_types) | set(new_members):
                by_ns[ns_of(t, known_types)].append(t)
            for ns in sorted(by_ns):
                s(f"#### `{ns}`")
                s("")
                s("```")
                for t in sorted(by_ns[ns]):
                    tm = new_types.get(t)
                    short = t[len(ns) + 1:] if t.startswith(ns + ".") else t
                    exp = f" [{tm.experimental}]" if tm is not None and tm.experimental else ""
                    s(f"{short}{exp}")
                    for l in type_lines(t, new_members.get(t, []), None, exceptions, "new"):
                        s(l)
                        n_sigs += 1
                s("```")
                s("")
            if new_ext:
                s("#### Extension members on new types")
                s("")
                for target in sorted(new_ext):
                    by_name, rows = ext_rows(new_ext[target], target, False, exceptions, "new")
                    n_sigs += len(rows)
                    s(f"`{target}`:")
                    s("")
                    emit_rows(s, rows)

        exp_count = defaultdict(int)
        for m in members:
            if m.experimental:
                exp_count[m.experimental] += 1
        summary.append((title, len(members), len(cmd_groups), sum(len(v) for v in cmd_groups.values()),
                        len(new_types), len(shipped_members) + len(shipped_ext),
                        sum(len(v) for v in shipped_members.values()) + sum(len(v) for v in shipped_ext.values()),
                        dict(exp_count), len(removed)))
        body += sec

    w("## Summary")
    w("")
    w("| package | API lines | command groups | group signatures | new types | shipped types touched | shipped-surface lines | experimental lines | removed |")
    w("|---|---:|---:|---:|---:|---:|---:|---|---:|")
    for title, n, g, gs, nt, st, sl, exp, rem in summary:
        e = ", ".join(f"{k}: {v}" for k, v in sorted(exp.items())) or "-"
        w(f"| {title} | {n} | {g} | {gs} | {nt} | {st} | {sl} | {e} | {rem} |")
    w("")
    w("## Exceptions to the conventions")
    w("")
    if not exceptions:
        w("None.")
    else:
        by_flag = OrderedDict()
        for where, sig, flags in exceptions:
            for f in flags:
                by_flag.setdefault(f, OrderedDict())[f"`{sig}`" + (" (shipped-surface change)" if where == "shipped" else "")] = 1
        for f in sorted(by_flag):
            w(f"- **{f}** ({len(by_flag[f])})")
            for x in by_flag[f]:
                w(f"  - {x}")
    w("")
    out += body
    target = os.path.join(os.path.dirname(os.path.abspath(__file__)), "unshipped-review.md")
    with io.open(target, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out) + "\n")
    print(f"wrote {target}")


if __name__ == "__main__":
    main()
