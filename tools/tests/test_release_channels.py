import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import textwrap
import unittest


ROOT = pathlib.Path(__file__).resolve().parents[2]


def workflow_script(name: str) -> str:
    workflow = (ROOT / ".github/workflows/docker.yml").read_text()
    step = re.search(
        r"(?ms)^      - name: " + re.escape(name) + r"\n(.*?)(?=^      - name:|^ {2,4}\S|\Z)",
        workflow,
    )
    if step is None:
        raise AssertionError(f"Missing workflow step: {name}")
    return textwrap.dedent(step.group(1).split("        run: |\n", 1)[1])


class ReleaseChannelTests(unittest.TestCase):
    def classify(self, version: str, ref_type: str, ref_name: str):
        script = workflow_script("Read canonical application version")
        with tempfile.TemporaryDirectory() as directory:
            temporary = pathlib.Path(directory)
            (temporary / "allstarr").mkdir()
            (temporary / "allstarr/AppVersion.cs").write_text(
                f'public const string Version = "{version}";\n'
            )
            output = temporary / "outputs"
            result = subprocess.run(
                ["bash", "-c", script],
                cwd=temporary,
                env=dict(
                    os.environ,
                    GITHUB_REF_TYPE=ref_type,
                    GITHUB_REF_NAME=ref_name,
                    GITHUB_OUTPUT=str(output),
                ),
                text=True,
                capture_output=True,
            )
            values = dict(
                line.split("=", 1)
                for line in output.read_text().splitlines()
                if "=" in line
            ) if output.exists() else {}
        return result, values

    def test_matching_release_tag_selects_stable(self):
        result, values = self.classify("3.1.0", "tag", "v3.1.0")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("3.1.0", values.get("version"))
        self.assertEqual("true", values.get("stable-release"))

    def test_branch_builds_do_not_move_stable(self):
        for branch in ("dev", "main", "beta"):
            with self.subTest(branch=branch):
                result, values = self.classify("3.1.0", "branch", branch)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("false", values.get("stable-release"))

    def test_preview_or_noncanonical_numeric_tags_do_not_move_stable(self):
        for version in ("3.1.0-beta.2", "3.1.0-rc.1", "3.1.0+build.1", "03.1.0"):
            with self.subTest(version=version):
                result, values = self.classify(version, "tag", "v" + version)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual("false", values.get("stable-release"))

    def test_mismatched_version_tag_cannot_publish(self):
        result, values = self.classify("3.1.0", "tag", "v3.1.1")
        self.assertNotEqual(0, result.returncode)
        self.assertNotEqual("true", values.get("stable-release"))


class StablePromotionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        result = subprocess.run(["bash", "-c", 'test "${BASH_VERSINFO[0]}" -ge 4'])
        if result.returncode:
            raise unittest.SkipTest("The publication workflow requires the runner's Bash 4 or newer.")

    def publish(self, promote: bool, unverified: bool = False):
        digest = "sha256:" + "a" * 64
        tags = ["ghcr.io/example/music:3.1.0", "ghcr.io/example/music:v3.1.0"]
        with tempfile.TemporaryDirectory() as directory:
            temporary = pathlib.Path(directory)
            calls = temporary / "calls"
            promoted = temporary / "promoted"
            docker = temporary / "docker"
            docker.write_text("#!" + sys.executable + "\n" + textwrap.dedent("""\
                import json,os,pathlib,sys
                arguments=sys.argv[1:]
                with pathlib.Path(os.environ['CALLS']).open('a') as output:
                    output.write(json.dumps(arguments)+'\\n')
                if arguments[:3]==['buildx','imagetools','inspect']:
                    image=arguments[3]
                    if image.endswith(':stable'):
                        if not pathlib.Path(os.environ['PROMOTED']).exists(): sys.exit(1)
                    digest=os.environ['PUBLISHED_DIGEST']
                    if os.environ['UNVERIFIED']=='true' and image.endswith(':v3.1.0'):
                        digest='sha256:'+'b'*64
                    print('Digest: '+digest)
                elif arguments[:4]==['buildx','imagetools','create','--tag']:
                    assert arguments[4]=='ghcr.io/example/music:stable'
                    assert arguments[5]=='ghcr.io/example/music@'+os.environ['PUBLISHED_DIGEST']
                    pathlib.Path(os.environ['PROMOTED']).write_text(arguments[5])
                else:
                    sys.exit(1)
                """))
            docker.chmod(0o755)
            sleep = temporary / "sleep"
            sleep.write_text("#!/bin/sh\nexit 0\n")
            sleep.chmod(0o755)
            result = subprocess.run(
                ["bash", "-c", workflow_script("Verify published manifest digest")],
                cwd=temporary,
                env=dict(
                    os.environ,
                    PATH=str(temporary) + os.pathsep + os.environ["PATH"],
                    PUBLISHED_DIGEST=digest,
                    PUBLISHED_TAGS="\n".join(tags),
                    PROMOTE_STABLE="true" if promote else "false",
                    CALLS=str(calls),
                    PROMOTED=str(promoted),
                    UNVERIFIED="true" if unverified else "false",
                ),
                capture_output=True,
                text=True,
            )
            log = [json.loads(line) for line in calls.read_text().splitlines()] if calls.exists() else []
            source = promoted.read_text() if promoted.exists() else None
        return result, log, source, digest, tags

    def test_verified_release_promotes_the_same_digest_after_all_tags_verify(self):
        result, calls, source, digest, tags = self.publish(True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("ghcr.io/example/music@" + digest, source)
        create = next(index for index, call in enumerate(calls) if call[2] == "create")
        self.assertEqual(tags, [call[3] for call in calls[:create]])
        self.assertEqual("ghcr.io/example/music:stable", calls[-1][3])

    def test_unverified_version_cannot_move_stable(self):
        result, calls, source, _, _ = self.publish(True, unverified=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIsNone(source)
        self.assertFalse(any(call[2] == "create" for call in calls))

    def test_branch_or_preview_does_not_promote_even_after_verification(self):
        result, calls, source, _, _ = self.publish(False)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIsNone(source)
        self.assertFalse(any(call[2] == "create" for call in calls))


class SignInHelperTests(unittest.TestCase):
    DIGESTS = {"AMD64_DIGEST": "sha256:" + "a" * 64, "ARM64_DIGEST": "sha256:" + "b" * 64}

    def tag(self, **overrides):
        environment = dict(self.DIGESTS, IMAGE="ghcr.io/example/helper",
                           TAGS="ghcr.io/example/helper:3.1.0\nghcr.io/example/helper:v3.1.0")
        environment.update(overrides)
        with tempfile.TemporaryDirectory() as directory:
            temporary = pathlib.Path(directory)
            docker = temporary / "docker"
            docker.write_text('#!/bin/sh\necho "$*" >> "$CALLS"\n')
            docker.chmod(0o755)
            result = subprocess.run(
                ["bash", "-c", workflow_script("Tag the sign-in helper for both architectures")],
                env=dict(os.environ, PATH=directory + os.pathsep + os.environ["PATH"],
                         CALLS=str(temporary / "calls"), **environment),
                capture_output=True, text=True)
            calls = temporary / "calls"
            return result, calls.read_text().splitlines() if calls.exists() else []

    def test_every_tag_names_both_architectures(self):
        result, calls = self.tag()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([
            "buildx imagetools create --tag ghcr.io/example/helper:3.1.0 --tag ghcr.io/example/helper:v3.1.0 "
            f"ghcr.io/example/helper@{self.DIGESTS['AMD64_DIGEST']} ghcr.io/example/helper@{self.DIGESTS['ARM64_DIGEST']}"
        ], calls)

    def test_a_missing_architecture_or_tag_publishes_nothing(self):
        for overrides in ({"ARM64_DIGEST": ""}, {"AMD64_DIGEST": ""}, {"TAGS": ""}):
            with self.subTest(overrides=overrides):
                result, calls = self.tag(**overrides)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual([], calls)


class ReleaseFilesTests(unittest.TestCase):
    def check(self, images: str, private: str = "", architectures=("amd64", "arm64")):
        with tempfile.TemporaryDirectory() as directory:
            docker = pathlib.Path(directory) / "docker"
            docker.write_text("#!" + sys.executable + "\n" + textwrap.dedent("""\
                import json,os,sys
                arguments=sys.argv[1:]
                if arguments==['compose','config','--images']:
                    print(os.environ['IMAGES'])
                elif arguments[:4]==['buildx','imagetools','inspect','--raw']:
                    if arguments[4]==os.environ['PRIVATE']: sys.exit('denied')
                    print(json.dumps({'manifests':[{'platform':{'os':'linux','architecture':name}}
                        for name in os.environ['ARCHITECTURES'].split()+['unknown']]}))
                else:
                    sys.exit(1)
                """))
            docker.chmod(0o755)
            return subprocess.run(
                ["bash", "-c", workflow_script("Check that anybody can pull the images")],
                env=dict(os.environ, PATH=directory + os.pathsep + os.environ["PATH"], VERSION="3.1.0",
                         IMAGES=images, PRIVATE=private, ARCHITECTURES=" ".join(architectures)),
                capture_output=True, text=True)

    def test_public_images_of_this_release_pass(self):
        result = self.check("ghcr.io/example/music:3.1.0\nghcr.io/example/helper:3.1.0")
        self.assertEqual(0, result.returncode, result.stderr)

    def test_an_image_people_cannot_run_keeps_the_files_off_the_release(self):
        helper = "ghcr.io/example/helper:3.1.0"
        for name, arguments in {
            "private package": {"images": helper, "private": helper},
            "another version": {"images": "ghcr.io/example/helper:3.0.0"},
            "no ARM image": {"images": helper, "architectures": ("amd64",)},
            "no image at all": {"images": ""},
        }.items():
            with self.subTest(name):
                self.assertNotEqual(0, self.check(**arguments).returncode)

    def attach(self, release_exists: bool):
        with tempfile.TemporaryDirectory() as directory:
            temporary = pathlib.Path(directory)
            (temporary / ".env.example").write_text("PROXY_PORT=5274\n")
            (temporary / "docker-compose.yml").write_text("services: {}\n")
            gh = temporary / "gh"
            gh.write_text('#!/bin/sh\nif [ "$2" = view ]; then exit "$MISSING"; fi\nls >> "$CALLS"\necho "$*" >> "$CALLS"\n')
            sleep = temporary / "sleep"
            sleep.write_text("#!/bin/sh\nexit 0\n")
            for program in (gh, sleep):
                program.chmod(0o755)
            calls = temporary / "calls"
            result = subprocess.run(
                ["bash", "-c", workflow_script("Attach the Compose file and the example settings to the release")],
                cwd=temporary,
                env=dict(os.environ, PATH=directory + os.pathsep + os.environ["PATH"], CALLS=str(calls),
                         GITHUB_REF_NAME="v3.1.0", MISSING="0" if release_exists else "1"),
                capture_output=True, text=True)
            return result, calls.read_text().splitlines() if calls.exists() else []

    def test_the_compose_file_and_example_settings_are_attached(self):
        result, calls = self.attach(True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("example.env", calls)
        self.assertEqual("release upload v3.1.0 docker-compose.yml docker-compose.new-jellyfin.yml "
                         "docker-compose.new-navidrome.yml example.env --clobber", calls[-1])

    def test_a_missing_release_is_reported(self):
        result, calls = self.attach(False)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("v3.1.0", result.stderr)
        self.assertEqual([], calls)


class MediaMirrorTests(unittest.TestCase):
    def rewrite(self, root):
        installer = (ROOT / "tools/ci/install-media-tools.sh").read_text()
        program = installer.split("<<'PY'\n", 1)[1].split("\nPY\n", 1)[0]
        result = subprocess.run([sys.executable, "-", str(root)], input=program,
                                text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)

    def test_direct_source_files_rewrite_only_the_azure_host(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            sources = root / "sources.list.d"
            sources.mkdir()
            legacy = root / "sources.list"
            legacy.write_text("deb http://azure.archive.ubuntu.com/ubuntu/ noble main\n")
            modern = sources / "ubuntu.sources"
            modern.write_text("URIs: https://azure.archive.ubuntu.com/ubuntu\nSuites: noble\n")
            other = sources / "other.list"
            original = "deb https://packages.microsoft.com/ubuntu/24.04/prod noble main\n"
            other.write_text(original)
            self.rewrite(root)
            self.assertEqual("deb https://archive.ubuntu.com/ubuntu/ noble main\n", legacy.read_text())
            self.assertEqual("URIs: https://archive.ubuntu.com/ubuntu\nSuites: noble\n", modern.read_text())
            self.assertEqual(original, other.read_text())
            modified = modern.stat().st_mtime_ns
            self.rewrite(root)
            self.assertEqual(modified, modern.stat().st_mtime_ns)

    def test_runner_mirror_file_rewrites_the_selected_mirror(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            sources = root / "sources.list.d"
            sources.mkdir()
            source = sources / "ubuntu.sources"
            original = "URIs: mirror+file:/etc/apt/apt-mirrors.txt\nSuites: noble noble-security\n"
            source.write_text(original)
            mirrors = root / "apt-mirrors.txt"
            mirrors.write_text("http://azure.archive.ubuntu.com/ubuntu/\tpriority:1\n"
                               "https://security.ubuntu.com/ubuntu/\tpriority:3\n")
            self.rewrite(root)
            self.assertEqual("https://archive.ubuntu.com/ubuntu/\tpriority:1\n"
                             "https://security.ubuntu.com/ubuntu/\tpriority:3\n", mirrors.read_text())
            self.assertEqual(original, source.read_text())

    def test_missing_source_files_are_not_created(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self.rewrite(root)
            self.assertEqual([], list(root.iterdir()))


if __name__ == "__main__":
    unittest.main()
