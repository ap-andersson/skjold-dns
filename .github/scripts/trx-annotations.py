"""Prints failed tests from TRX reports as GitHub annotations, so they show on the run's summary page."""
import glob
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def escape(text: str) -> str:
    return text.replace("%", "%25").replace("\r", "").replace("\n", "%0A")


failed = 0
for path in glob.glob(sys.argv[1] + "/**/*.trx", recursive=True):
    for result in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", NS):
        if result.get("outcome") != "Failed":
            continue
        failed += 1
        message = result.findtext(".//t:Message", default="", namespaces=NS)
        trace = result.findtext(".//t:StackTrace", default="", namespaces=NS)
        print(f"::error title={escape(result.get('testName', 'test'))}::{escape((message + chr(10) + trace)[:4000])}")
print(f"{failed} failed test(s)")
