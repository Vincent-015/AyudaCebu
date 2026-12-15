"""Screenshots every screen for every role from both servers (see serve-pair.cjs) and pixel-diffs them.
Usage: python capture.py [output folder]   (needs: pip install playwright pillow; playwright install chromium)"""
import json, sys, datetime, pathlib
from PIL import Image, ImageChops
from playwright.sync_api import sync_playwright

HERE = pathlib.Path(__file__).parent
OUT = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else HERE / "screenshots"
pair = json.loads((HERE / "pair.json").read_text())
browser_time = datetime.datetime.fromtimestamp(pair["browserTime"] / 1000, datetime.timezone.utc)
ids = pair["ids"]

PUBLIC = ["#/", "#/login", "#/register", "#/register?role=household", "#/forgot-password"]
ROLES = {
    "household": ("household@example.com", "household", ["overview", "request", "history", "profile"],
                  [("request-details", f"openRequest({json.dumps(ids['food'])})"), ("request-chat", f"openRequestChat({json.dumps(ids['food'])})")]),
    "pending-household": ("pending@example.com", "household", ["overview", "request", "profile"], []),
    "official": ("official@example.com", "barangay", ["overview", "accounts", "pending", "donations", "all", "profile"],
                 [("request-chat", f"openRequestChat({json.dumps(ids['food'])})"), ("donation-details", f"openGeneralDonationDetails({json.dumps(ids['general'])})")]),
    "donor": ("donor@example.com", "donor", ["overview", "browse", "donations", "profile"],
              [("donor-group", "openDonorGroup('Apas','Utility')"), ("pledge", f"openPledge({json.dumps(ids['water'])})")]),
    "dsws": ("admin@example.com", "dsws", ["overview", "officials", "barangays", "requests", "reports", "profile"],
             [("report-dialog", "exportReport()")]),
}
WIDTHS = {"desktop": (1440, 900), "mobile": (390, 844)}


def settle(page):
    page.wait_for_load_state("networkidle")
    page.wait_for_timeout(1500)


def shoot(page, path):
    path.parent.mkdir(parents=True, exist_ok=True)
    page.screenshot(path=str(path), full_page=True, animations="disabled", caret="hide")


def capture(browser, server, base):
    shots = []
    for width_name, (w, h) in WIDTHS.items():
        context = browser.new_context(viewport={"width": w, "height": h}, device_scale_factor=1)
        page = context.new_page()
        page.clock.install(time=browser_time)
        page.clock.pause_at(browser_time)
        for route in PUBLIC:
            page.goto(base + "/" + route)
            settle(page)
            name = f"public{route.replace('#/', '-').replace('?', '-').replace('=', '-').rstrip('-') or '-landing'}"
            shots.append((f"{width_name}/{name}.png", page))
            shoot(page, OUT / server / f"{width_name}/{name}.png")
        context.close()
        for role, (email, route_name, tabs, modals) in ROLES.items():
            context = browser.new_context(viewport={"width": w, "height": h}, device_scale_factor=1)
            page = context.new_page()
            page.clock.install(time=browser_time)
            page.clock.pause_at(browser_time)
            page.goto(base + "/#/login")
            settle(page)
            page.fill("#loginEmail", email)
            page.fill("#loginPassword", pair["password"])
            page.click("button[type=submit]")
            for _ in range(100):  # wait_for_function needs eval, which the app's CSP correctly forbids
                if page.evaluate("location.hash").startswith(f"#/{route_name}"):
                    break
                page.wait_for_timeout(100)
            else:
                raise RuntimeError(f"{server}: login as {email} did not reach the {route_name} dashboard")
            settle(page)
            for tab in tabs:
                page.evaluate(f"location.hash = '#/{route_name}/{tab}'")
                settle(page)
                shoot(page, OUT / server / f"{width_name}/{role}-{tab}.png")
            for modal, script in modals:
                page.evaluate(f"location.hash = '#/{route_name}/overview'")
                settle(page)
                page.evaluate(script)
                settle(page)
                shoot(page, OUT / server / f"{width_name}/{role}-modal-{modal}.png")
            context.close()


with sync_playwright() as playwright:
    browser = playwright.chromium.launch(executable_path="/usr/bin/google-chrome" if pathlib.Path("/usr/bin/google-chrome").exists() else None)
    capture(browser, "node", pair["node"])
    capture(browser, "cs", pair["cs"])
    browser.close()

report, identical, noise, different = [], 0, 0, 0
for node_shot in sorted((OUT / "node").rglob("*.png")):
    relative = node_shot.relative_to(OUT / "node")
    cs_shot = OUT / "cs" / relative
    a, b = Image.open(node_shot).convert("RGB"), Image.open(cs_shot).convert("RGB")
    if a.size != b.size:
        different += 1
        report.append(f"DIFF {relative}: size {a.size} vs {b.size}")
        continue
    delta = ImageChops.difference(a, b)
    box = delta.getbbox()
    if box is None:
        identical += 1
        continue
    worst = max(band.getextrema()[1] for band in delta.split())
    if worst <= 2:  # anti-aliasing rounding between two page loads; invisible (at most 2/255 per channel)
        noise += 1
        report.append(f"NOISE {relative}: max channel delta {worst}/255 in box {box}")
    else:
        different += 1
        report.append(f"DIFF {relative}: max channel delta {worst}/255 in box {box}")
summary = f"{identical + noise + different} screenshot pairs: {identical} pixel-identical, {noise} identical within rendering noise (<=2/255), {different} different"
(OUT / "report.txt").write_text(summary + "\n" + "\n".join(report) + "\n")
print(summary)
print("\n".join(report))
