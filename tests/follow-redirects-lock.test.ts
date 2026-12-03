import { readFileSync } from "node:fs";
import { expect, test } from "vitest";

interface PackageLock {
    packages: Record<string, { version: string } | undefined>;
}

test("locks follow-redirects to a release that includes the 1.16.2 security fixes", () => {
    const lock = JSON.parse(
        readFileSync(new URL("../package-lock.json", import.meta.url), "utf8"),
    ) as PackageLock;
    const version = lock.packages["node_modules/follow-redirects"]?.version ?? "";
    const release = /^1\.(\d+)\.(\d+)$/.exec(version);

    expect(release, `Expected a stable 1.x release, found ${version}`).not.toBeNull();
    const minor = Number(release?.[1]);
    const patch = Number(release?.[2]);
    expect(minor > 16 || (minor === 16 && patch >= 2)).toBe(true);
});
