from html.parser import HTMLParser
from pathlib import Path
from urllib.parse import unquote, urlsplit


class SitePage(HTMLParser):
    def __init__(self):
        super().__init__()
        self.ids = set()
        self.links = []
        self.errors = []

    def handle_starttag(self, tag, attrs):
        attributes = dict(attrs)
        element_id = attributes.get("id")
        if element_id:
            if element_id in self.ids:
                self.errors.append(f"Duplicate id: {element_id}")
            self.ids.add(element_id)
        if tag == "img" and "alt" not in attributes:
            self.errors.append(f"Missing alt attribute: {attributes.get('src')}")
        for name in ("href", "src"):
            if attributes.get(name):
                self.links.append(attributes[name])


site = Path(__file__).resolve().parents[2] / "site"
pages = {}
for page_path in sorted(site.rglob("*.html")):
    page = SitePage()
    page.feed(page_path.read_text(encoding="utf-8"))
    page.close()
    pages[page_path] = page

if site / "index.html" not in pages:
    raise SystemExit("Missing site/index.html")

errors = []
for page_path, page in pages.items():
    for link in page.links:
        url = urlsplit(link)
        if url.scheme == "https" and url.netloc:
            continue
        if url.scheme or url.netloc or url.path.startswith("/"):
            page.errors.append(f"Use HTTPS or a relative link: {link}")
            continue
        target = (page_path.parent / unquote(url.path)).resolve() if url.path else page_path
        if not target.is_relative_to(site) or not target.is_file():
            page.errors.append(f"Missing site file: {link}")
        elif target in pages and url.fragment and unquote(url.fragment) not in pages[target].ids:
            page.errors.append(f"Missing page anchor: {link}")

    name = page_path.relative_to(site)
    errors.extend(f"{name}: {error}" for error in page.errors)
    print(f"Checked {len(page.links)} link and image references in {name}.")
if errors:
    raise SystemExit("\n".join(errors))
