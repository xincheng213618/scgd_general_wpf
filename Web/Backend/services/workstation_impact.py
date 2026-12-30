"""Compare an explicit acceptance inventory with real or hypothetical plugin packages."""

from __future__ import annotations

from dataclasses import dataclass

from services.workstations import validate_plugin_id, validate_version, version_parts


@dataclass(frozen=True)
class ReleasePreview:
    host: str
    component: str
    target: str
    current: str
    planned: bool
    minimum: str

    @classmethod
    def parse(cls, query: dict) -> ReleasePreview:
        component = validate_plugin_id(query["componentId"]) if query.get("componentId") else ""
        if query.get("planned", "false") not in ("true", "false"):
            raise ValueError("请明确选择目录版本或拟发布版本")
        planned = query.get("planned") == "true"

        def version(key, label):
            return validate_version(query[key], label) if query.get(key) else ""

        host = version("hostVersion", "目标主程序版本")
        target = version("targetVersion", "候选组件版本")
        current = version("currentVersion", "试算起始版本")
        minimum = version("minimumHost", "拟发布包的最低主程序版本")
        if (target or current or planned) and not component:
            raise ValueError("指定组件版本前请选择项目包或插件")
        if planned and not target:
            raise ValueError("请填写拟发布的组件版本")
        if minimum and not planned:
            raise ValueError("目录版本的最低主程序要求来自包索引，不可修改")
        if current and not host:
            raise ValueError("按起始版本单独试算时请指定目标主程序版本")
        return cls(host=host, component=component, target=target, current=current, planned=planned, minimum=minimum)


def _compatibility(package: dict | None, host_version: tuple[int, ...] | None) -> str:
    if package is None:
        return "missing"
    if package.get("problem"):
        return package["problem"]
    required = package["requiresVersion"]
    if required:
        minimum = version_parts(required)
        if minimum is None:
            return "invalidRequirement"
        if not host_version:
            return "unknownHost"
        if host_version < minimum:
            return "blocked"
    return "compatible"


def _transition(current: tuple[int, ...] | None, target: tuple[int, ...] | None) -> str:
    if not current or not target:
        return "unknown"
    if current == target:
        return "same"
    return "upgrade" if current < target else "downgrade"


def _matching_package(packages: list[dict], version: str) -> dict | None:
    # Prefer the actual download name if multiple numeric aliases exist.
    exact = next((p for p in packages if p["version"] == version), None)
    if exact:
        return exact
    parts = version_parts(version)
    return next((p for p in packages if version_parts(p["version"]) == parts), None)


def _batch_block(entry: dict, component_id: str, current: tuple[int, ...]) -> dict | None:
    # The desktop asks for detailed package metadata only after its exact
    # installed ID returns a newer version from batch-version-check.
    if component_id != entry["id"]:
        return {"reason": "idCase", "requestedId": component_id}
    latest = entry["latestVersion"]
    parts = version_parts(latest)
    if not parts or parts <= current:
        return {"reason": "notNewer" if parts else "invalidPointer", "latestVersion": latest}
    return None


def _evaluate_component(component: dict, host: str, entry: dict | None, ready: bool, plan: ReleasePreview) -> dict:
    current = version_parts(component["version"])
    target = version_parts(plan.target)
    host_parts = version_parts(host)
    packages = entry["packages"] if entry else []
    state = entry["state"] if entry else ("missing" if ready else "pending")
    recorded = _matching_package(packages, component["version"])
    recorded_status = _compatibility(recorded, host_parts) if state == "ready" else state
    best = next((p for p in packages if version_parts(p["version"]) > current
                 and _compatibility(p, host_parts) == "compatible"), None)
    if plan.planned:
        selected = {"version": plan.target, "requiresVersion": plan.minimum, "source": "planned", "hashPending": False}
    elif target:
        selected = _matching_package(packages, plan.target)
    else:
        selected = packages[0] if packages else None
    status = _compatibility(selected, host_parts) if selected else ("missing" if state == "ready" else state)
    if status == "compatible":
        status = _transition(current, version_parts(selected["version"]))
        if not target and status == "downgrade":
            status = "ahead"
    result = {
        **component, "id": entry.get("id", component["id"]) if entry else component["id"],
        "recordedStatus": recorded_status,
        "recordedMinimum": recorded["requiresVersion"] if recorded else None,
        "candidate": selected, "status": status,
        "alternative": best if best and selected != best and status not in ("upgrade", "same", "downgrade") else None,
    }
    if entry and not best and entry.get("marker"):
        marker = entry["marker"]
        if version_parts(marker["version"]) > current and _compatibility(marker, host_parts) == "compatible":
            result["marker"] = marker
    if entry and not plan.planned and (best or "marker" in result):
        block = _batch_block(entry, component["id"], current)
        if block:
            result["batchBlock"] = block
            if status == "upgrade":
                result["status"] = "manualOnly"
    if plan.component and packages:
        # Only expand the candidate list for a single named component. A full
        # workstation inventory can include dozens of unrelated packages.
        choices = []
        for package in packages[:100]:
            reason = _compatibility(package, host_parts)
            if reason == "compatible":
                reason = _transition(current, version_parts(package["version"]))
                if reason == "upgrade" and "batchBlock" in result:
                    reason = "manualOnly"
            choices.append({**package, "status": reason})
        result["choices"] = choices
        result["moreChoices"] = len(packages) > len(choices)
    return result


def evaluate_release(scope: dict, catalog: dict, plan: ReleasePreview) -> dict:
    """Each row keeps the last reported app version separate from the planned host."""
    def evaluate(item: dict, host: str):
        return _evaluate_component(item, host, catalog.get(item["id"].casefold()), scope["catalogReady"], plan)

    for station in scope["items"]:
        baseline = station["baselineVersion"]
        host = plan.host or baseline
        station["hostVersion"] = host
        station["hostChange"] = _transition(version_parts(baseline), version_parts(host))
        station["components"] = [evaluate(item, host) for item in station["components"]]
    scope["manual"] = evaluate(
        {"id": plan.component, "version": plan.current}, plan.host,
    ) if plan.current else None
    return scope
