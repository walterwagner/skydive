"""Instant commands: a small English grammar matched before any model call.

    open <app or folder>       -> open "<name>"
    scroll up|down [N]         -> scroll X Y 0 DY   (N notches of 3 lines, default 3)
    scroll down a [full] page | page down | scroll up 2 pages | half a page
                               -> scroll X Y 0 DY   (a page is 85% of the frame height)
    next tab | previous tab    -> press control+tab | press control+shift+tab
    zoom in | zoom out         -> press cmd+= | press cmd+-   (ctrl on Windows and Linux)
    find | open the find bar | go back | go forward | reload | new tab | undo
    (and Spanish: buscar en esta página, atrás, adelante, recargar, nueva pestaña, deshacer)
                               -> press cmd+f | cmd+[ | cmd+] | cmd+r | cmd+t | cmd+z
                                  (ctrl+f, alt+left, alt+right, ctrl+r, ctrl+t, ctrl+z off macOS)
                                  all but undo only in a known browser (is_browser)
    press <key chord>          -> press <chord>
    click | double click | right click   -> at the pointer
    type <text>                -> type "<text>"
    again | a little more      -> within 15 s of a scroll: the same scroll
                                  (a little more: half of it)
    another page | one more page -> the same scroll again within 15 s, else one page down

A match becomes ordinary command lines. The session runs them through the
safety gate and its mode (dry-run, background, drive) exactly like lines a
model wrote. Anything else, including a phrase that only looks like one of
these ("open the settings and turn on dark mode", "type a reply to Anna"),
returns None and goes to the model as before. No model, network or key is
needed for a match.
"""

from __future__ import annotations

import math
import re
import unicodedata
from dataclasses import dataclass

from .act.keys import parse_combo
from .platforms import resolve_platform
from .commands import MAX_TYPE_CHARS, quote
from .commands import MAX_OPEN_CHARS as MAX_LINK_CHARS
from .open_links import instant_link, link_error

REPEAT_WINDOW_S = 15.0
NOTCH_PX = 120  # one scroll notch: 3 lines of 40 px in screenshot space
DEFAULT_NOTCHES = 3
MAX_NOTCHES = 30
MAX_OPEN_CHARS = 60
PAGE_FRACTION = 0.85  # a page: this much of the frame height, so a little context stays
MAX_PAGES = 10

# Words that make a phrase a task for the model rather than an instant command.
_TASKY = re.compile(
    r"\b(and|then|in|into|on|onto|to|with|for|from|at|about|after|before|until|so|that|which|if"
    r"|e|ent[aã]o|depois|antes|com|para|pra|em|no|na|nos|nas|sobre|at[eé]|se|que|quando)\b|[,;:!?]",
    re.I,
)
_ARTICLE = re.compile(r"^(a|an|the|my|some|this|that|new|o|os|as|um|uma|uns|umas|meu|minha|esse|essa|este|esta|novo|nova)\b", re.I)
_OPEN_NAME = re.compile(r"^[\w .'&+~/-]+$")
_POLITE = re.compile(
    r"^(?:please\s+|por\s+favor[,\s]+|hey\s+(?:freefall|skydive)[,\s]+|ei\s+(?:freefall|skydive)[,\s]+"
    r"|(?:freefall|skydive)[,\s]+|can\s+you\s+|could\s+you\s+|(?:voc[eê]\s+)?pode\s+)+",
    re.I,
)
# For trailing words (also app, folder and key below), match only the last
# separator and strip the rest. On a miss, \s+ retries at every space in a run.
_PLEASE_SUFFIX = re.compile(r"\s(?:please|por\s+favor)[.!]*$", re.I)
_SCROLL = re.compile(
    r"^(?:scroll\s+(up|down)(?:\s+(?:by\s+)?(\d{1,3})(?:\s+(?:times|notches|steps|lines))?|\s+(a\s+(?:little\s+)?bit|a\s+little|a\s+lot|more))?"
    r"|rol(?:ar|a)\s+(?:(?:para|pra)\s+)?(cima|baixo)(?:\s+(\d{1,3})(?:\s+(?:vezes|linhas|passos))?|\s+(um\s+pouquinho|um\s+pouco|pouco|muito|bastante|mais))?)$",
    re.I,
)
_NUM = {
    "a": 1,
    "one": 1,
    "1": 1,
    "two": 2,
    "three": 3,
    "four": 4,
    "five": 5,
    "uma": 1,
    "um": 1,
    "duas": 2,
    "dois": 2,
    "três": 3,
    "tres": 3,
    "quatro": 4,
    "cinco": 5,
}
_PAGE_SCROLL = re.compile(
    r"^(?:(?:scroll|go|move)\s+(up|down)\s+(?:by\s+)?"
    r"(?:(half)\s+(?:a\s+|of\s+a\s+)?|(a|one|two|three|four|five|\d{1,2})\s+(?:full\s+|whole\s+|entire\s+)?)"
    r"(?:page|screen)s?"
    r"|(?:rol(?:ar|a)\s+(?:(?:para|pra)\s+)?(cima|baixo)|(?:(sub(?:ir|a)|sobe)|(desc(?:er|a)|desce)))\s+"
    r"(?:(meia)\s+|(uma|um|duas|dois|tr[eê]s|quatro|cinco|\d{1,2})\s+(?:inteira\s+)?)?"
    r"(?:p[aá]gina|tela)s?)$",
    re.I,
)
_PAGE_KEY = re.compile(r"^(?:page\s+(up|down)|p[aá]gina\s+(?:(?:para|pra)\s+)?(cima|baixo))$", re.I)
_ANOTHER_PAGE = re.compile(
    r"^(?:another|one\s+more|next)\s+(?:full\s+)?(?:page|screen)$|^another(?:\s+one)?$"
    r"|^(?:outra|mais\s+uma|pr[oó]xima)\s+(?:p[aá]gina|tela)$",
    re.I,
)
_TAB = re.compile(
    r"^(?:(?:(?:go|switch)\s+to\s+)?(?:the\s+)?(next|previous|prev)\s+tab"
    r"|(?:(?:ir|vai|mud(?:ar|a)|troc(?:ar|a))\s+(?:para|pra)\s+)?(?:a\s+)?(?:(pr[oó]xima)\s+aba|aba\s+(seguinte|anterior)))$",
    re.I,
)
_ZOOM = re.compile(r"^(?:zoom\s+(in|out)|(aument(?:ar|a)|dar|d[aá]|diminu(?:ir|i)|tir(?:ar|a))\s+(?:o\s+)?zoom)$", re.I)
_CLICK = re.compile(
    r"^(?:(?:(double|right)[\s-]+)?click(?:\s+(?:here|there|it|that))?"
    r"|clic(?:ar|a)(?:\s+(?:aqui|ali|nisso|duas\s+vezes))?"
    r"|clique\s+(duplo|direito)|bot[aã]o\s+direito)$",
    re.I,
)
# Common app shortcuts, English and Spanish, by exact phrasing only: anything
# longer ("find Jev on this page", "go back to the inbox") goes to the model.
# Each is one key chord, so nothing is typed and no text field is involved.
_SHORTCUT_PHRASES = {
    "find": (
        r"find|find\s+(?:on|in)\s+(?:this\s+|the\s+)?page|(?:open|show)\s+(?:the\s+)?find(?:\s+bar)?"
        r"|search\s+(?:on\s+)?(?:this|the)\s+page"
        r"|abr[ea]\s+(?:la\s+)?barra\s+de\s+b[uú]squeda|buscar\s+en\s+(?:la|esta)\s+p[aá]gina"
        r"|(?:busc(?:ar|a)|procur(?:ar|a))\s+n(?:a|esta)\s+p[aá]gina"
    ),
    "back": (
        r"(?:go\s+)?back|go\s+back\s+a\s+page|(?:ir\s+)?atr[aá]s|vuelve\s+atr[aá]s|volver(?:\s+atr[aá]s)?|regresar"
        r"|volt(?:ar|a)(?:\s+(?:uma\s+)?p[aá]gina)?"
    ),
    "forward": r"go\s+forward|(?:ir\s+)?adelante|avanzar|avan[cç](?:ar|a)",  # a bare "forward" could mean an email
    "reload": (
        r"(?:reload|refresh)(?:\s+(?:the|this)\s+page)?"
        r"|(?:recarga|recargar|actualiza|actualizar)(?:\s+(?:la|esta)\s+p[aá]gina)?"
        r"|(?:recarreg(?:ar|a)|atualiz(?:ar|a))(?:\s+(?:a|esta)\s+p[aá]gina)?"
    ),
    "new_tab": (
        r"(?:open\s+)?(?:a\s+)?new\s+tab|(?:abr[ea]\s+)?(?:una\s+)?nueva\s+pesta[nñ]a"
        r"|(?:abr(?:ir|e|a)\s+)?(?:uma\s+)?nova\s+aba"
    ),
    "undo": r"undo(?:\s+(?:that|it|this))?|deshac(?:er|e)(?:\s+eso)?|desfaz(?:er)?(?:\s+isso)?",
    "show_desktop": (
        r"(?:minimize|minimise)\s+all(?:\s+windows)?|show\s+(?:the\s+)?desktop"
        r"|(?:minimiz(?:ar|a|e)|escond(?:er|e|a))\s+(?:tudo|todas(?:\s+as\s+janelas)?)"
        r"|mostr(?:ar|a|e)\s+(?:a\s+)?[aá]rea\s+de\s+trabalho|(?:ir|vai)\s+(?:para|pra)\s+(?:a\s+)?[aá]rea\s+de\s+trabalho"
    ),
    "switch_window": r"(?:switch|next)\s+window|(?:troc(?:ar|a)|altern(?:ar|a)|mud(?:ar|a))\s+(?:de\s+)?janela",
}
_SHORTCUT = re.compile("^(?:" + "|".join(f"(?P<{name}>{rx})" for name, rx in _SHORTCUT_PHRASES.items()) + ")$", re.I)
# These keys mean something else outside a browser: cmd+r is Run in Xcode and
# Reply in Mail, cmd+[ outdents in code editors, cmd+t opens the Fonts panel
# in Mail, cmd+f finds in the source, not on a page. They run locally only
# when the app input goes to is a known browser; anywhere else (or when the
# brain does not know the app) the phrase goes to the model. Undo is global.
BROWSER_ONLY = frozenset({"find", "back", "forward", "reload", "new_tab"})
# Browser app names as the clients report them (macOS localizedName, the
# Windows and Linux target's name), lowercased, without ".exe".
_BROWSER_NAMES = frozenset(
    {
        "chrome",
        "msedge",
        "edge",
        "arc",
        "orion",
        "zen",
        "zen browser",
        "duckduckgo",
        "librewolf",
        "waterfox",
        "floorp",
        "vivaldi",
        "sigmaos",
        "dia",
        "comet",
        "thorium",
        "yandex",
        "whale",
        "naver whale",
        "epiphany",
        "gnome web",
        "konqueror",
    }
)
# Families with channels and editions: "Google Chrome Canary", "Firefox
# Developer Edition", "Safari Technology Preview", "Microsoft Edge Beta".
_BROWSER_FAMILY = re.compile(
    r"^(?:google\s+chrome|chromium|microsoft\s+edge|mozilla\s+firefox|firefox|safari|brave(?:\s+browser)?|opera)"
    r"(?:\s.*)?$"
)


def is_browser(app: str | None) -> bool:
    """True when `app` (a reported or target app name) is a known web browser."""
    if not isinstance(app, str):
        return False
    name = re.sub(r"\.exe$", "", app.strip().lower()).strip()
    return name in _BROWSER_NAMES or bool(_BROWSER_FAMILY.match(name))


def _shortcut_keys(name: str, platform: str | None) -> tuple[str, ...]:
    mac = resolve_platform(platform) == "macos"
    if name == "back":
        return ("cmd", "[") if mac else ("alt", "left")
    if name == "forward":
        return ("cmd", "]") if mac else ("alt", "right")
    if name == "show_desktop":
        return ("cmd", "f3") if mac else ("cmd", "d")  # Win+D on Windows
    if name == "switch_window":
        return ("cmd", "tab") if mac else ("alt", "tab")
    key = {"find": "f", "reload": "r", "new_tab": "t", "undo": "z"}[name]
    return ("cmd" if mac else "control", key)


_REPEAT = re.compile(
    r"^(?:(again|once\s+more|one\s+more\s+time|keep\s+going|keep\s+scrolling|scroll\s+more|more"
    r"|de\s+novo|novamente|mais\s+uma\s+vez|continua|continuar\s+rolando|rolar\s+mais)"
    r"|((?:a\s+)?(?:little|tiny|bit|wee)(?:\s+bit)?\s+more"
    r"|(?:s[oó]\s+)?mais\s+um\s+pou(?:co|quinho)|um\s+pou(?:co|quinho)\s+mais))$",
    re.I,
)


class InstantError(ValueError):
    """A matched command that cannot run here; the message is for the user."""


@dataclass(frozen=True)
class Intent:
    kind: str  # open | scroll | press | click | type | repeat
    text: str = ""  # open: the name; type: the text
    keys: tuple[str, ...] = ()
    dx: int = 0
    dy: int = 0
    button: str = "left"
    count: int = 1
    scale: float = 1.0  # repeat: 1 = again, 0.5 = a little more
    pages: float = 0.0  # scroll: signed pages (down > 0); plan() turns it into pixels of the frame


def _quoted(s: str) -> str | None:
    s = s.strip()
    if len(s) >= 2 and s[0] == s[-1] and s[0] in "\"'“":
        return s[1:-1]
    if len(s) >= 2 and s[0] == "“" and s[-1] == "”":
        return s[1:-1]
    return None


def match(
    text: str,
    *,
    last_scroll: tuple[float, int, int] | None = None,
    now: float | None = None,
    platform: str | None = None,
    app: str | None = None,
) -> Intent | None:
    """The instant command `text` asks for, or None (send it to the model).

    `last_scroll` is (time, dx, dy) of the last scroll that ran in this
    session; "again" and "a little more" match only within 15 s of it.
    `platform` (session.create; None: the brain's own OS): zoom uses ctrl off macOS.
    `app` is the app input goes to (the target app, else the frontmost app
    the client reports; None: unknown). Find, back, forward, reload and new
    tab match only when it is a known browser (BROWSER_ONLY).
    """
    if not isinstance(text, str) or "\n" in text.strip() or len(text) > MAX_TYPE_CHARS + 16:
        return None
    # Do this before stripping sentence punctuation: a final dot or ! may
    # belong to the address. Keep multi-part requests on the planner path.
    request = _POLITE.sub("", text.strip())
    if please := _PLEASE_SUFFIX.search(request):
        request = request[: please.start()].rstrip().removesuffix(",")
    if match_open := re.fullmatch(r"(?:open|abrir|abre|abra)\s+(.+)", request, re.I):
        rest = match_open[1]
        quoted = _quoted(rest)
        if quoted is not None or not any(c.isspace() for c in rest):
            link = instant_link(quoted or rest)
            # A dictated sentence ends in a full stop: "Open Amazon.com."
            # Retry an unquoted bare name without one trailing period, and
            # keep the result only when it is an https link to a host with a
            # real TLD. Quoted addresses and anything with a path, query or
            # fragment keep the period, which may belong to the address.
            # App names win: "Notes." and "Safari.app." are no host, so they
            # stay app names below. The retry runs before accepting a
            # scheme-like reading ("example.org:8443." reads as a scheme).
            if (
                quoted is None
                and rest.endswith(".")
                and not any(c in rest for c in "/#?")
                and (link is None or not link.startswith("https://"))
            ):
                retry = instant_link(rest[:-1])
                if retry is not None and retry.startswith("https://"):
                    link = retry
            if link:
                return Intent("open", text=link)
    s = request.replace("’", "'").rstrip(" .!").strip()
    if not s:
        return None
    low = s.lower()
    # Split the verb on any whitespace run, not just a literal space: pasted
    # or dictated text may carry a tab or nonbreaking space after the verb
    # ("press\tcmd+t"), which must not send the command to the model (#422).
    verb_match = re.match(r"^(\S+)(?:\s+(.*))?$", s, re.S)
    if verb_match is None:
        return None
    verb = verb_match.group(1).lower()
    rest = (verb_match.group(2) or "").strip()

    # Quoted words are text to act on, never a shortcut ("search 'undo'").
    if not any(q in s for q in "\"'“”‘«»"):
        # Dictation and some keyboards send decomposed accents ("atra" plus a
        # combining acute), which the phrases below never match. Normalise
        # only this copy: the text that gets typed must stay as it was sent.
        m = _SHORTCUT.match(unicodedata.normalize("NFC", low).lstrip("¡¿").strip())
        if m and m.lastgroup:
            if m.lastgroup in BROWSER_ONLY and not is_browser(app):
                # Not here, and not as anything else either: "open the find
                # bar" must not become `open "find bar"`.
                return None
            return Intent("press", keys=_shortcut_keys(m.lastgroup, platform))

    if verb in ("type", "digitar", "digita", "escrever", "escreve") and rest:
        q = _quoted(rest)
        if q is not None:
            body = q
        else:
            # Unquoted: literal text only when it does not read like a task
            # ("type a reply to Anna" goes to the model; quote it to type it).
            body = rest
            if _ARTICLE.match(body) or _TASKY.search(body):
                return None
        if not body or len(body) > MAX_TYPE_CHARS or "\n" in body or not body.isprintable():
            return None
        return Intent("type", text=body)

    if verb in ("open", "abrir", "abre", "abra") and rest:
        name = re.sub(r"^(the|my|o|a|meu|minha)\s+", "", rest, flags=re.I).strip()
        is_folder_phrase = bool(re.match(r"^(pasta|folder)\s+", name, flags=re.I))
        name = re.sub(r"^(pasta|app|aplicativo)\s+(?:de\s+|do\s+|da\s+)?", "", name, flags=re.I).strip()
        name = re.sub(r"\s(app|application|aplicativo)$", "", name, flags=re.I).strip()
        name = re.sub(r"\s(folder|pasta)$", "", name, flags=re.I).strip()
        if (
            not name
            or len(name) > MAX_OPEN_CHARS
            or len(name.split()) > 3
            or not _OPEN_NAME.match(name)
            or _ARTICLE.match(name)
            or _TASKY.search(name)
            or (
                not is_folder_phrase
                and re.search(r"\b(do|da|dos|das|de|janela|aba|site|arquivo|documento|projeto)\b", name, re.I)
            )
            or name.lower()
            in {"tab", "window", "it", "this", "that", "up", "a new tab", "new tab", "aba", "janela", "isso", "nova aba"}
        ):
            return None
        return Intent("open", text=name)

    low_nfc = unicodedata.normalize("NFC", low)
    m = _SCROLL.match(low_nfc)
    if m:
        direction = m.group(1) or m.group(4)
        sign = 1 if direction in ("down", "baixo") else -1
        notches = DEFAULT_NOTCHES
        count_raw = m.group(2) or m.group(5)
        qual = m.group(3) or m.group(6)
        if count_raw:
            notches = int(count_raw)
            if not 1 <= notches <= MAX_NOTCHES:
                return None
        elif qual:
            notches = (
                8
                if ("lot" in qual or "muito" in qual or "bastante" in qual)
                else DEFAULT_NOTCHES if qual in ("more", "mais") else 1
            )
        return Intent("scroll", dy=sign * notches * NOTCH_PX)

    m = _PAGE_SCROLL.match(low_nfc)
    if m:
        direction = m.group(1) or m.group(4) or m.group(5) or m.group(6)
        sign = 1 if direction in ("down", "baixo", "descer", "desce", "desca", "desça") else -1
        if m.group(2) or m.group(7):
            return Intent("scroll", pages=sign * 0.5)
        qty_raw = m.group(3) or m.group(8)
        n = 1 if qty_raw is None else (_NUM.get(qty_raw) or int(qty_raw))
        if not 1 <= n <= MAX_PAGES:
            return None
        return Intent("scroll", pages=float(sign * n))

    m = _PAGE_KEY.match(low_nfc)
    if m:
        direction = m.group(1) or m.group(2)
        return Intent("scroll", pages=1.0 if direction in ("down", "baixo") else -1.0)

    if _ANOTHER_PAGE.match(low_nfc):
        if last_scroll is not None and now is not None:
            t, dx, dy = last_scroll
            if 0 <= now - t <= REPEAT_WINDOW_S and (dx or dy):
                return Intent("repeat", dx=dx, dy=dy)
        if low_nfc.startswith("another") and "page" not in low_nfc and "screen" not in low_nfc:
            return None  # a bare "another" means nothing without a scroll just before
        return Intent("scroll", pages=1.0)

    m = _TAB.match(low_nfc)
    if m:
        is_next = bool(m.group(1) == "next" or m.group(2) or m.group(3) == "seguinte")
        keys = ("control", "tab") if is_next else ("control", "shift", "tab")
        return Intent("press", keys=keys)

    m = _ZOOM.match(low_nfc)
    if m:
        shortcut = "cmd" if resolve_platform(platform) == "macos" else "control"  # ctrl on Windows and Linux
        zoom_in = m.group(1) == "in" or m.group(2) in ("aumentar", "aumenta", "dar", "da", "dá")
        return Intent("press", keys=(shortcut, "=") if zoom_in else (shortcut, "-"))

    if verb in ("press", "apertar", "aperta", "pressionar", "pressiona") and rest:
        chord = re.sub(r"^(the|a|o)\s+", "", rest, flags=re.I)
        chord = re.sub(r"^tecla\s+", "", chord, flags=re.I)
        chord = re.sub(r"\s(key|keys)$", "", chord, flags=re.I).strip()
        words = chord.replace("+", " ").split()
        if not words or len(words) > 5:
            return None
        keys = parse_combo("+".join(words))
        if keys is None:
            return None
        return Intent("press", keys=tuple(keys))

    m = _CLICK.match(low_nfc)
    if m:
        modifier = m.group(1) or m.group(2)
        if modifier in ("double", "duplo") or "duas vezes" in low_nfc:
            return Intent("click", count=2)
        if modifier in ("right", "direito") or "direito" in low_nfc:
            return Intent("click", button="right")
        return Intent("click")

    m = _REPEAT.match(low_nfc)
    if m and last_scroll is not None and now is not None:
        t, dx, dy = last_scroll
        if 0 <= now - t <= REPEAT_WINDOW_S and (dx or dy):
            return Intent("repeat", dx=dx, dy=dy, scale=0.5 if m.group(2) else 1.0)
    return None


def _scaled(v: int, k: float) -> int:
    """`v` times `k`, at least one 40 px line, same direction."""
    if not v:
        return 0
    return int(math.copysign(max(40, round(abs(v) * k)), v))


def plan(intent: Intent, width: int, height: int, pointer: tuple[int, int] | None = None) -> list[str]:
    """Command lines for `intent` on a frame of `width` x `height` pixels.

    `pointer` is the user's pointer in that frame's pixels, or None when it
    is unknown or outside the frame. Scrolls land at the pointer when known
    (the pointer then does not jump), else at the frame centre. A click
    needs the pointer.
    """
    if width <= 0 or height <= 0:
        raise InstantError("no screen frame yet")
    if pointer is not None and not (0 <= pointer[0] < width and 0 <= pointer[1] < height):
        pointer = None
    x, y = pointer if pointer is not None else (width // 2, height // 2)
    k = intent.kind
    if k == "scroll":
        dy = intent.dy
        if intent.pages:
            dy = int(math.copysign(max(NOTCH_PX, round(abs(intent.pages) * height * PAGE_FRACTION)), intent.pages))
        return [f"scroll {x} {y} {intent.dx} {dy}"]
    if k == "repeat":
        return [f"scroll {x} {y} {_scaled(intent.dx, intent.scale)} {_scaled(intent.dy, intent.scale)}"]
    if k == "press":
        return ["press " + "+".join(intent.keys)]
    if k == "type":
        return ["type " + quote(intent.text)]
    if k == "open":
        if error := link_error(intent.text):
            raise InstantError(error)
        if len(intent.text) > MAX_LINK_CHARS:
            raise InstantError(f"open address exceeds {MAX_LINK_CHARS} characters")
        return ["open " + quote(intent.text)]
    if k == "click":
        if pointer is None:
            raise InstantError(
                "Point at what to click, then hold the talk keys and say “click”: "
                "the pointer is not over the screen Freefall sees."
            )
        if intent.count == 2:
            return [f"double {x} {y}"]
        return [f"click {x} {y}" + (" right" if intent.button == "right" else "")]
    raise InstantError(f"unknown instant command {k!r}")


def pointer_in_frame(gx: float, gy: float, frame, displays: dict) -> tuple[int, int] | None:
    """Global Quartz point -> pixels of `frame`, or None when outside it.

    A cropped frame (target-app capture) carries `region` [x, y, w, h] in
    global points; a whole-display frame maps through its display's origin
    and size from `session.create`.
    """
    if not (isinstance(gx, (int, float)) and isinstance(gy, (int, float)) and math.isfinite(gx) and math.isfinite(gy)):
        return None
    region = frame.meta.get("region")
    if isinstance(region, list) and len(region) == 4 and all(isinstance(v, (int, float)) for v in region):
        ox, oy, w_pt, h_pt = region
    else:
        d = displays.get(frame.meta.get("display"))
        if not d:
            return None
        try:
            ox, oy = float(d["origin"][0]), float(d["origin"][1])
            w_pt, h_pt = float(d["width_pt"]), float(d["height_pt"])
        except (KeyError, IndexError, TypeError, ValueError):
            return None
    if not (w_pt > 0 and h_pt > 0):
        return None
    lx, ly = gx - ox, gy - oy
    if not (0 <= lx < w_pt and 0 <= ly < h_pt):
        return None
    return int(lx * frame.width / w_pt), int(ly * frame.height / h_pt)
