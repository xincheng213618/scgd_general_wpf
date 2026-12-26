"""Opt-in TOTP for browser sessions. Machine credentials do not enter this flow."""
from __future__ import annotations

import hashlib
import hmac
import os
import re
import secrets
import time
from contextlib import closing
from datetime import datetime, timezone

from cryptography.fernet import Fernet, InvalidToken as InvalidCiphertext
from cryptography.hazmat.primitives.hashes import SHA1
from cryptography.hazmat.primitives.twofactor import InvalidToken
from cryptography.hazmat.primitives.twofactor.totp import TOTP

from db_cache import CacheManager
from services.session_service import insert_user_session

CHALLENGE_SECONDS = 300
MAX_FAILURES = 5
COOLDOWN_SECONDS = 300
RECOVERY_COUNT = 8


class FactorError(Exception):
    def __init__(self, message: str, status: int = 400, retry_after: int = 0):
        super().__init__(message)
        self.status = status
        self.retry_after = retry_after


def _expired():
    return FactorError("验证请求已失效，请重新开始", 410)


def _vault(cache, db, *, create=False):
    # Never replace a lost key. Existing users must not silently lose their bindings.
    path = cache.db_path.parent / "two-factor.key"
    try:
        if create and not path.exists():
            if db.execute("SELECT 1 FROM two_factor_accounts WHERE seed IS NOT NULL LIMIT 1").fetchone():
                raise FileNotFoundError()
            flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
            with os.fdopen(os.open(path, flags, 0o600), "wb") as key_file:
                key_file.write(Fernet.generate_key())
        return Fernet(path.read_bytes())
    except (OSError, ValueError) as exc:
        raise FactorError("两步验证密钥不可用，请联系服务器管理员", 503) from exc


def _totp(cache, db, sealed):
    try:
        return TOTP(_vault(cache, db).decrypt(sealed), 6, SHA1(), 30)
    except InvalidCiphertext as exc:
        raise FactorError("无法读取验证器绑定，请联系服务器管理员", 503) from exc


def _digest(value: str) -> bytes:
    return hashlib.sha256(value.encode("ascii")).digest()


def _factor(db, subject):
    return db.execute("SELECT * FROM two_factor_accounts WHERE subject=?", (subject,)).fetchone()


def _status(db, subject):
    row = db.execute(
        """SELECT seed IS NOT NULL AS enabled,
                  (SELECT COUNT(*) FROM two_factor_recovery WHERE subject=?) AS remaining
           FROM two_factor_accounts WHERE subject=?""", (subject, subject)
    ).fetchone()
    return {"enabled": bool(row and row["enabled"]), "remaining": row["remaining"] if row else 0}


def status(cache: CacheManager, subject: int):
    with closing(cache.get_read_db()) as db:
        return _status(db, subject)


def config_version(cache: CacheManager) -> int:
    with closing(cache.get_read_db()) as db:
        row = db.execute("SELECT version FROM two_factor_accounts WHERE subject=0").fetchone()
        return row["version"] if row else 0


def _check_lock(factor, now):
    if factor and factor["locked_until"] > now:
        raise FactorError("两步验证尝试过于频繁，请稍后再试", 429, factor["locked_until"] - now)


def _verify(cache, db, factor, code, now, *, setup_seed=None):
    """Called inside BEGIN IMMEDIATE. Commit only the counter on an invalid attempt."""
    _check_lock(factor, now)
    subject = factor["subject"]
    step = None
    recovery = False
    if re.fullmatch(r"[0-9]{6}", code):
        verifier = _totp(cache, db, setup_seed if setup_seed is not None else factor["seed"])
        for candidate in (now // 30, now // 30 - 1, now // 30 + 1):
            try:
                verifier.verify(code.encode("ascii"), candidate * 30)
            except InvalidToken:
                continue
            if setup_seed is not None or candidate > factor["last_step"]:
                step = candidate
            break
    elif setup_seed is None:
        normalized = code.replace("-", "").lower()
        if re.fullmatch("[a-f0-9]{32}", normalized):
            recovery = db.execute("DELETE FROM two_factor_recovery WHERE subject=? AND digest=?",
                                  (subject, _digest(normalized))).rowcount == 1
    if step is None and not recovery:
        reset = now - factor["window_start"] >= COOLDOWN_SECONDS
        failures = 1 if reset else factor["failures"] + 1
        until = now + COOLDOWN_SECONDS if failures >= MAX_FAILURES else 0
        db.execute("UPDATE two_factor_accounts SET failures=?,window_start=?,locked_until=? WHERE subject=?",
                   (failures, now if reset else factor["window_start"], until, subject))
        db.commit()
        if until:
            raise FactorError("两步验证尝试过于频繁，请稍后再试", 429, COOLDOWN_SECONDS)
        raise FactorError("验证码不正确或已使用，请检查恢复码或等待下一组动态码")
    db.execute("""UPDATE two_factor_accounts SET last_step=COALESCE(?,last_step),
                  failures=0,window_start=0,locked_until=0 WHERE subject=?""", (step, subject))
    return recovery


def _new_codes(db, subject):
    db.execute("DELETE FROM two_factor_recovery WHERE subject=?", (subject,))
    codes = [secrets.token_hex(16) for _ in range(RECOVERY_COUNT)]
    db.executemany("INSERT INTO two_factor_recovery(subject,digest) VALUES (?,?)",
                   [(subject, _digest(c)) for c in codes])
    return ["-".join(c[i:i + 8] for i in range(0, 32, 8)) for c in codes]


def _account(db, subject, credential_version, config_name, config_tag):
    if not subject:
        if not config_name or not hmac.compare_digest(config_tag, credential_version):
            raise _expired()
        return {"username": config_name, "role": "admin"}
    row = db.execute("""SELECT id,username,role,auth_version,must_change_password FROM users
                        WHERE id=? AND is_active=1 AND auth_version=?""", (subject, credential_version)).fetchone()
    if not row or row["username"].casefold() == config_name.casefold():
        raise _expired()
    return dict(row)


def _issue_session(db, user, factor, ip, agent, *, login):
    if user.get("id") is None:
        user["factor_version"] = factor["version"] if factor else 0
    else:
        if login:
            db.execute("UPDATE users SET last_login_at=? WHERE id=?",
                       (datetime.now(timezone.utc).isoformat(), user["id"]))
        user["login_session_id"] = insert_user_session(db, user["id"], user["auth_version"], ip, agent)
    return user


def _challenge(db, subject, version, now, *, destination="", remember=False, setup_seed=None):
    db.execute("DELETE FROM two_factor_challenges WHERE expires_at<=?", (now,))
    # Bound abandoned password submissions without disturbing normal parallel sign-ins.
    db.execute("""DELETE FROM two_factor_challenges WHERE rowid IN (
                  SELECT rowid FROM two_factor_challenges WHERE subject=?
                  ORDER BY rowid DESC LIMIT -1 OFFSET 7)""", (subject,))
    token = secrets.token_urlsafe(32)
    db.execute("""INSERT INTO two_factor_challenges
                  (id,subject,credential_version,expires_at,setup_seed,destination,remember)
                  VALUES (?,?,?,?,?,?,?)""",
               (token, subject, version, now + CHALLENGE_SECONDS, setup_seed, destination, remember))
    return token


def cancel(cache, token):
    if token:
        with closing(cache.get_db()) as db, db:
            db.execute("DELETE FROM two_factor_challenges WHERE id=?", (token,))


def start_login(cache, user, config_name, config_tag, destination, remember, ip, agent):
    subject = user.get("id", 0)
    version = str(user["auth_version"]) if subject else config_tag
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        user = _account(db, subject, version, config_name, config_tag)
        factor = _factor(db, subject)
        if not factor or factor["seed"] is None:
            return _issue_session(db, user, factor, ip, agent, login=True), None
        now = int(time.time())
        _check_lock(factor, now)
        return None, _challenge(db, subject, version, now, destination=destination, remember=remember)


def _pending(db, token, now, *, setup):
    row = db.execute("SELECT * FROM two_factor_challenges WHERE id=? AND expires_at>?",
                     (token, now)).fetchone()
    if not row or (row["setup_seed"] is not None) != setup:
        raise _expired()
    return row


def complete_login(cache, token, code, config_name, config_tag, ip, agent):
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        now = int(time.time())
        pending = _pending(db, token, now, setup=False)
        subject = pending["subject"]
        user = _account(db, subject, pending["credential_version"], config_name, config_tag)
        factor = _factor(db, subject)
        if not factor or factor["seed"] is None:
            raise _expired()
        recovered = _verify(cache, db, factor, code, now)
        db.execute("DELETE FROM two_factor_challenges WHERE id=?", (token,))
        return (_issue_session(db, user, factor, ip, agent, login=True),
                pending["destination"], bool(pending["remember"]), recovered)


def begin_setup(cache, subject, version, config_name, config_tag):
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        user = _account(db, subject, version, config_name, config_tag)
        now = int(time.time())
        db.execute("""INSERT INTO two_factor_accounts(subject,user_id) VALUES (?,?)
                      ON CONFLICT(subject) DO NOTHING""", (subject, subject or None))
        factor = _factor(db, subject)
        _check_lock(factor, now)
        if factor["seed"] is not None:
            raise FactorError("该账号已开启两步验证", 409)
        seed = secrets.token_bytes(20)
        sealed = _vault(cache, db, create=True).encrypt(seed)
        db.execute("DELETE FROM two_factor_challenges WHERE subject=?", (subject,))
        token = _challenge(db, subject, version, now, setup_seed=sealed)
        uri = TOTP(seed, 6, SHA1(), 30).get_provisioning_uri(user["username"], "ColorVision")
        return token, uri


def change_factor(cache, action, subject, version, config_name, config_tag, token, code, ip, agent):
    """Bind, disable or replace recovery codes and invalidate every previous login."""
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        now = int(time.time())
        user = _account(db, subject, version, config_name, config_tag)
        factor = _factor(db, subject)
        if not factor:
            raise _expired()
        if action == "confirm":
            setup = _pending(db, token, now, setup=True)
            if setup["subject"] != subject or setup["credential_version"] != version or factor["seed"] is not None:
                raise _expired()
            seed = setup["setup_seed"]
            _verify(cache, db, factor, code, now, setup_seed=seed)
        elif action in {"disable", "recovery"} and factor["seed"] is not None:
            _verify(cache, db, factor, code, now)
            seed = None if action == "disable" else factor["seed"]
        else:
            raise _expired()

        db.execute("DELETE FROM two_factor_challenges WHERE subject=?", (subject,))
        db.execute("UPDATE two_factor_accounts SET version=?,seed=? WHERE subject=?",
                   (secrets.randbits(62) + 1, seed, subject))
        if seed is None:
            db.execute("DELETE FROM two_factor_recovery WHERE subject=?", (subject,))
            codes = []
        else:
            codes = _new_codes(db, subject)
        if subject:
            db.execute("UPDATE users SET auth_version=auth_version+1 WHERE id=?", (subject,))
            user["auth_version"] += 1
            db.execute("""UPDATE user_sessions SET revoked_at=?,revoke_reason='two_factor_changed'
                          WHERE user_id=? AND revoked_at IS NULL""", (datetime.now(timezone.utc).isoformat(), subject))
        _issue_session(db, user, _factor(db, subject), ip, agent, login=False)
        return user, {**_status(db, subject), "recovery_codes": codes}
