"""Generate the README homepage, schema downloads, and data contract visualization."""

import re
import shutil
from pathlib import Path

from aind_physiology_hsfp.data_contract import render_dataset

ROOT = Path(__file__).resolve().parents[1]
DOCS = ROOT / "docs"
REPO_URL = "https://github.com/AllenNeuralDynamics/Aind.Physiology.Hsfp/blob/main"


def main() -> None:
    readme = (ROOT / "README.md").read_text(encoding="utf-8")
    readme = re.sub(r"(?ms)^<!-- exclude-from-docs -->\n.*?^<!-- /exclude-from-docs -->\n?", "", readme)
    readme = readme.replace("](LICENSE)", f"]({REPO_URL}/LICENSE)").replace("](./src/", f"]({REPO_URL}/src/")
    (DOCS / "index.md").write_text(readme, encoding="utf-8")

    shutil.copytree(ROOT / "schema", DOCS / "schema", dirs_exist_ok=True)

    assets = DOCS / "assets"
    assets.mkdir(exist_ok=True)
    fragment = f'<div class="dataset-tree">\n{render_dataset()}\n</div>\n'
    (assets / "dataset.html").write_text(fragment, encoding="utf-8")


if __name__ == "__main__":
    main()
