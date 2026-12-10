#!/usr/bin/env python3
"""Check that a package carries one lib/ folder and one dependency group per platform, that
every assembly in it has its XML documentation file beside it, and that the audio feature's package
carries a native library for every RID it claims.

NuGet selects a lib/ folder and a dependency group by nearest-framework match, so a missing
platform is not an error: a net10.0-windows consumer of a package with no Windows folder compiles
against the net10.0 folder instead and ships the Linux assembly, and a missing dependency group
falls back to the net10.0 one. Both failures are silent at every stage except this one, which is
why the pack job opens every package rather than trusting that `dotnet pack` succeeded.

A missing native is the same kind of silence one level down. Kolvir.Feature.Audio is a thin C# face
over a Rust library, and a RID with no runtimes/<rid>/native/ folder installs, compiles, starts and
then has no arithmetic to play a sound with - on a platform nobody builds locally. --rids is the
list the package's tree is compared with, so the folders and the list cannot drift apart.

The documentation file is the same kind of silent failure. `<summary>` comments live in
`lib/<tfm>/<assembly>.xml`, which the SDK writes only when `GenerateDocumentationFile` is set, and
a package without it still installs, still compiles and still runs - it just gives a consumer no
IntelliSense and no doc popups, which is exactly the kind of thing nobody notices until someone
files a bug about it.

The expected shape is in FEATURE-COST-POLICY.md section 4: one folder and one group per platform,
the group holding that platform's whole closure, and an empty group where a platform needs no
extra packages. Every package here is multi-targeted the same way, so the check applies to the
library and the backends as well as to the features.

Usage: check-package-layout.py <package.nupkg>...
Exit code 1 if any package is missing a folder, a group or a documentation file.
"""

import sys
import xml.etree.ElementTree as ET
import zipfile


def local_name(tag):
	"""The element name without its namespace, so the nuspec namespace version does not matter."""
	return tag.rsplit('}', 1)[-1]


def native_artifact(rid):
	"""Return the file cargo writes for a RID, which is the name every layer keeps."""
	if rid.startswith('win-'):
		return 'kolvir_audio.dll'
	if rid.startswith('osx-'):
		return 'libkolvir_audio.dylib'
	return 'libkolvir_audio.so'


def read_rids(path):
	"""Return the RIDs in a runtimes.txt, in file order, comments and blanks dropped."""
	rids = []
	with open(path, encoding='utf-8') as map_file:
		for line in map_file:
			line = line.strip()
			if not line or line.startswith('#'):
				continue
			rids.append(line.split()[0])
	return rids


def check_natives(path, names, rids, rid_map):
	"""Problems with one package's runtimes/ tree, compared against the RID list it ships.

	The audio feature is the one package here that carries a native library, and it is the one
	package whose usefulness is entirely in that tree: a RID missing from it is a platform where the
	package installs, compiles and then has no arithmetic to play a sound with. Nothing else in the
	build notices, because a native asset is not part of a dependency group or a lib/ folder.
	"""
	if not rids:
		return []

	problems = []
	present = {}
	for name in names:
		parts = name.split('/')
		if len(parts) == 4 and parts[0] == 'runtimes' and parts[2] == 'native':
			present.setdefault(parts[1], []).append(parts[3])

	for rid in rids:
		artifact = native_artifact(rid)
		if artifact not in present.get(rid, []):
			problems.append(f'runtimes/{rid}/native/{artifact} is missing, so a {rid} consumer '
							f'has no library to load')

	for rid in sorted(set(present) - set(rids)):
		problems.append(f'runtimes/{rid} is in the package but not in {rid_map}, so the two lists '
						f'of RIDs it ships have disagreed')

	return problems


def inspect(path, rid_map=None):
	"""Return (problems, folders, groups, documented) for one package."""
	try:
		package = zipfile.ZipFile(path)
	except (OSError, zipfile.BadZipFile) as error:
		return [f'cannot be read as a package: {error}'], [], [], [], []

	with package:
		names = package.namelist()
		nuspec = next((name for name in names if name.lower().endswith('.nuspec')), None)
		if nuspec is None:
			return ['no .nuspec in the package'], [], [], [], []
		root = ET.fromstring(package.read(nuspec))
		package_id = root.find('./{*}metadata/{*}id')

	rids = read_rids(rid_map) if rid_map else []
	problems = []

	# Only the feature that carries a native library is held to it; the rest have no runtimes/ tree
	# and asking them for one would be inventing a rule.
	if rids and package_id is not None and package_id.text == 'Kolvir.Feature.Audio':
		problems.extend(check_natives(path, names, rids, rid_map))

	# What the package actually holds, printed whether or not it is right: a missing RID is either a
	# tree that never reached the project or a path that packed differently from how it is spelled
	# here, and those two are told apart by looking rather than by another CI run.
	natives = sorted(name for name in names if 'kolvir_audio' in name or 'runtimes/' in name)

	folders = sorted({name.split('/')[1] for name in names
					  if name.startswith('lib/') and name.count('/') >= 2})
	groups = sorted({group.get('targetFramework') or '(any)'
					 for group in root.iter() if local_name(group.tag) == 'group'})

	if not folders:
		problems.append('no lib/ folder, so the package has nothing to compile against')
	for folder in folders:
		if folder not in groups:
			problems.append(f'lib/{folder} has no dependency group of the same name, so a '
							f'{folder} consumer inherits another platform\'s dependencies')
	for group in groups:
		if group not in folders:
			problems.append(f'dependency group {group} has no lib/ folder of the same name, so '
							f'it can only be selected by a platform the package cannot compile '
							f'for')
	for name in names:
		# lib/<tfm>/<assembly>.dll beside lib/<tfm>/<assembly>.xml: an assembly shipped without
		# its documentation file installs and runs, and silently gives up its IntelliSense.
		if not name.startswith('lib/') or not name.lower().endswith('.dll'):
			continue
		documentation = name[:-len('.dll')] + '.xml'
		if documentation not in names:
			problems.append(f'{name} has no documentation file ({documentation}) beside it, so a '
							f'consumer of it gets no IntelliSense and no doc popups')

	documented = sorted({name.split('/')[1] for name in names
						 if name.startswith('lib/') and name.lower().endswith('.xml')})
	return problems, folders, groups, documented, natives


def main(paths, rid_map=None):
	if not paths:
		print('error: no packages given')
		return 1

	status = 0
	for path in paths:
		problems, folders, groups, documented, natives = inspect(path, rid_map)
		print(f'### {path}')
		print()
		print('| platform | lib/ folder | dependency group | documentation |')
		print('| --- | --- | --- | --- |')
		for folder in folders:
			print(f'| {folder} | yes | {"yes" if folder in groups else "**missing**"} | '
				  f'{"yes" if folder in documented else "**missing**"} |')
		for group in groups:
			if group not in folders:
				print(f'| {group} | **missing** | yes | n/a |')
		print()
		if natives:
			print('| native | path |')
			print('| --- | --- |')
			for name in natives:
				print(f'| {name.split("/")[1]} | `{name}` |')
			print()
		for problem in problems:
			print(f'error: {path}: {problem}')
		status |= 1 if problems else 0
	return status


if __name__ == '__main__':
	# --rids names the list a package's runtimes/ tree is checked against (the audio feature's
	# native, one folder per RID). It is an option rather than a positional so that the package paths
	# stay the whole of the positional arguments, the way callers already pass them.
	arguments = sys.argv[1:]
	rids = None
	if '--rids' in arguments:
		index = arguments.index('--rids')
		rids = arguments[index + 1]
		del arguments[index:index + 2]
	sys.exit(main(arguments, rids))
