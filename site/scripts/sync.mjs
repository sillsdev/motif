import { execFileSync } from 'node:child_process';
import { access, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { syncSiteContent } from './sync-core.mjs';
import { validateProductionSyncArguments, validateProductionHelpExport } from './production-inputs.mjs';
import { resolveSyntheticSampleRoot } from './synthetic-sample-inputs.mjs';

const site = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const repository = path.resolve(site, '..');

function argument(argv, name) {
	const index = argv.indexOf(name);
	if (index >= 0) return argv[index + 1];
	const inline = argv.find((value) => value.startsWith(name + '='));
	return inline?.slice(name.length + 1);
}

async function firstExisting(...paths) {
	for (const candidate of paths) {
		try {
			await access(candidate);
			return candidate;
		} catch {
		}
	}
	return paths[0];
}

function productionArguments(argv) {
	if (process.env.MOTIF_SITE_SYNC_MODE !== 'production') return argv;
	const result = [...argv];
	if (!result.includes('--production')) result.push('--production');
	const environmentOptions = [
		['--help-export', 'MOTIF_HELP_EXPORT'],
		['--help-root', 'MOTIF_HELP_CONTENT_ROOT'],
		['--api-xml', 'MOTIF_CONTRACT_XML'],
		['--samples-root', 'MOTIF_SAMPLES_ROOT'],
		['--samples-out', 'MOTIF_SAMPLES_OUT'],
		['--docs-root', 'MOTIF_DOCS_ROOT'],
		['--configuration', 'MOTIF_BUILD_CONFIGURATION'],
	];
	for (const [option, variable] of environmentOptions) {
		if (process.env[variable]) result.push(option, process.env[variable]);
	}
	return result;
}

// The released Help of the CLI that ./build.ps1 built, with the worker root redirected away from the user's own.
async function exportBuiltHelp() {
	helpExportScratch = await mkdtemp(path.join(os.tmpdir(), 'motif-site-help-'));
	const cli = path.join(repository, 'bin', 'Debug', process.platform === 'win32' ? 'motif.exe' : 'motif');
	const env = { ...process.env, MOTIF_WORKER_ROOT: path.join(helpExportScratch, 'worker') };
	delete env.MOTIF_DEVELOPER_COMMANDS;
	delete env.MOTIF_AUTONOMOUS;
	const exportPath = path.join(helpExportScratch, 'help-export.json');
	try {
		await writeFile(exportPath, execFileSync(cli, ['help', '--all', '--json'], { env, maxBuffer: 64 * 1024 * 1024 }));
	} catch (error) {
		throw new Error('Run ./build.ps1 first or pass --help-export: ' + error.message);
	}
	return exportPath;
}

const argv = productionArguments(process.argv.slice(2));
const production = validateProductionSyncArguments(argv, { repository, site });
const fixtureRoot = path.join(site, 'fixtures');
let helpExportPath;
let helpExportScratch;
let samplesRoot;
let samplesOut;
let docsRoot;
let apiXmlPath;

if (production) {
	helpExportPath = production.helpExport;
	samplesRoot = production.samplesRoot;
	samplesOut = production.samplesOut;
	docsRoot = production.docsRoot;
	apiXmlPath = production.apiXml;
	await validateProductionHelpExport(helpExportPath, production.helpRoot);
} else {
	helpExportPath = argument(argv, '--help-export') ?? process.env.MOTIF_HELP_EXPORT ?? await exportBuiltHelp();
	const samplesRootOption = argument(argv, '--samples-root') ?? process.env.MOTIF_SAMPLES_ROOT;
	const samplesOutOption = argument(argv, '--samples-out');
	samplesRoot = await resolveSyntheticSampleRoot(repository, samplesRootOption);
	samplesOut = samplesOutOption
		? path.resolve(samplesOutOption)
		: await firstExisting(path.join(repository, 'bin', 'Debug', 'samples'), path.join(fixtureRoot, 'samples'));
	docsRoot = path.join(repository, 'docs');
	apiXmlPath = argument(argv, '--api-xml') ?? process.env.MOTIF_CONTRACT_XML ?? await firstExisting(
		path.join(repository, 'bin', 'Debug', 'SIL.Motif.Contract.xml'),
		path.join(fixtureRoot, 'SIL.Motif.Contract.xml'),
	);
}

if (production) await resolveSyntheticSampleRoot(repository, production.samplesRoot);

const result = await syncSiteContent({
	repository, site, helpExportPath, docsRoot, apiXmlPath, samplesRoot, samplesOut,
});
if (helpExportScratch) await rm(helpExportScratch, { recursive: true, force: true });
process.stdout.write('Synced ' + result.entries + ' help entries, ' + result.samples + ' samples, and ' + result.learnLessons + ' Learn lessons.\n');
