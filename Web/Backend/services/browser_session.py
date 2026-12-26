"""Keep an opted-in login across restarts without extending it on cookie rewrites."""

from datetime import datetime, timedelta, timezone

from flask import session
from flask.sessions import SecureCookieSessionInterface


def remember_login() -> None:
    session["remember_until"] = datetime.now(timezone.utc) + timedelta(days=30)


class BrowserSessionInterface(SecureCookieSessionInterface):
    def open_session(self, app, request):
        current = super().open_session(app, request)
        if current:
            deadline = current.get("remember_until")
            if deadline is not None and deadline <= datetime.now(timezone.utc):
                current.clear()
        return current

    def get_expiration_time(self, app, session):
        return session.get("remember_until") or super().get_expiration_time(app, session)
