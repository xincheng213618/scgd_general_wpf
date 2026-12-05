"""Flask response/decorator adapters for the shared AuthPolicy."""

from __future__ import annotations

from functools import wraps
from typing import Any, Callable

from flask import abort, current_app, jsonify, make_response, redirect, request, session, url_for

from routes.browser_auth import apply_basic_auth_challenge
from services.auth_policy import AuthPolicy
from routes.request_context import current_request_context, set_authenticated_request_context


def check_web_session_auth() -> bool:
    return bool(
        session.get("authenticated")
        and not session.get("must_change_password")
    )


def is_configured_admin_session(username: str) -> bool:
    return bool(
        username
        and check_web_session_auth()
        and session.get("user_id") is None
        and session.get("username") == username
    )


def require_web_auth(view_func):
    @wraps(view_func)
    def wrapper(*args, **kwargs):
        if not check_web_session_auth():
            try:
                login_url = url_for("public_pages.login_page", next=request.url)
            except Exception:
                login_url = url_for("login_page", next=request.url)
            return redirect(login_url)
        return view_func(*args, **kwargs)

    return wrapper


def make_authorize_upload(
    auth_policy: AuthPolicy,
    json_error: Callable[..., Any],
):
    def _unauthorized_response():
        if request.path.startswith("/api/"):
            response = json_error("Authentication required", 401)
        else:
            response = current_app.response_class("Authentication required", status=401)
        return apply_basic_auth_challenge(response, "ColorVision Marketplace")

    def authorize_upload(required_scope: str):
        request_context = current_request_context()
        required_scopes = [required_scope]
        decision = auth_policy.authorize(
            request_context,
            required_scopes,
            allow_admin_session=False,
            allow_user_session=True,
        )
        if decision.reason == "password_change_required":
            abort(make_response(jsonify({
                "error": "Password change required",
                "status": 403,
                "code": "password_change_required",
                "next": "/account?password_change=required",
            }), 403))
        if decision.forbidden:
            abort(make_response(jsonify({
                "error": "Insufficient scope",
                "code": "insufficient_scope",
                "required": required_scopes,
                "status": 403,
            }), 403))
        if not decision.allowed:
            abort(_unauthorized_response())
        set_authenticated_request_context(request_context.with_actor(decision.principal))

    return authorize_upload


def make_require_upload_auth(auth_policy: AuthPolicy, json_error: Callable[..., Any]):
    authorize_upload = make_authorize_upload(auth_policy, json_error)

    def require_upload_auth(view_func):
        @wraps(view_func)
        def wrapper(*args, **kwargs):
            authorize_upload("plugin:publish")
            return view_func(*args, **kwargs)

        return wrapper

    return require_upload_auth
