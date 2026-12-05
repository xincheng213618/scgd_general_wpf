"""Render Markdown consistently for both publication and web views."""

from markupsafe import Markup

try:
    import markdown as _markdown_mod
except ImportError:
    _markdown_mod = None


def render_markdown(text: str | None) -> Markup:
    if not text:
        return Markup("")
    if _markdown_mod is None:
        return Markup(f'<pre style="white-space:pre-wrap;margin:0;">{Markup.escape(text)}</pre>')
    return Markup(_markdown_mod.markdown(text, extensions=["extra", "sane_lists", "nl2br"], output_format="html5"))
