#!/usr/bin/env python3
"""Portable contracts for the WinDbg bundle downloader and its security boundaries."""
import re
import shutil
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SERVICE = ROOT / 'GlassSettings/Services/WinDbgInstallerService.cs'
STATE = ROOT / 'GlassSettings/Services/WinDbgBundleDownloadState.cs'
HARNESS = ROOT / 'contributing/tests/windbg-download-harness/WinDbgBundleDownloadHarness.csproj'


def read(path):
    return path.read_text(encoding='utf-8')


class WinDbgInstallerContractTests(unittest.TestCase):
    def test_size_limit_is_two_gib_and_applies_to_headers_and_stream(self):
        state = read(STATE)
        self.assertIn('MaxBundleSizeBytes = 2L * 1024L * 1024L * 1024L', state)
        self.assertNotRegex(read(SERVICE), r'MaxBundleSizeBytes\s*=\s*1024L')
        self.assertIn('GuardSize(contentLength.Value, "reported")', state)
        self.assertIn('GuardSize(range.Length.Value, "reported")', state)
        self.assertIn('if (read > MaxBundleSizeBytes - Downloaded)', state)
        self.assertIn('GuardSize(Downloaded + read, "received")', state)
        self.assertIn('WinDbg package size exceeds safety limit', state)

    def test_partial_ranges_require_matching_offset_length_and_total(self):
        state = read(STATE)
        self.assertIn('range.From.Value != Downloaded', state)
        self.assertIn('range.Length.Value <= range.To.Value', state)
        self.assertIn('TotalBytes.HasValue && TotalBytes.Value != range.Length.Value', state)
        self.assertIn('headers.ContentLength.Value != segmentLength', state)
        self.assertIn('if (!_partialResponse)\n                return true;', state)
        self.assertIn('if (TotalBytes.HasValue && Downloaded == TotalBytes.Value)\n                return true;', state)
        self.assertIn('A 206 without a full length', state)
        self.assertNotRegex(state, r'TotalBytes\s*=\s*Downloaded\s*\+\s*headers\.ContentLength')

    def test_resume_never_appends_to_a_mismatched_or_restarted_file(self):
        service = read(SERVICE)
        state = read(STATE)
        self.assertIn('state.Downloaded > 0 && (!File.Exists(destinationPath) || new FileInfo(destinationPath).Length != state.Downloaded)', service)
        self.assertIn('resumed ? FileMode.Open : FileMode.Create', service)
        self.assertIn('fileStream.Length != state.Downloaded', service)
        self.assertIn('fileStream.Seek(state.Downloaded, SeekOrigin.Begin)', service)
        self.assertIn('if (!File.Exists(destinationPath) || new FileInfo(destinationPath).Length != state.Downloaded)', service)
        self.assertIn('if (Downloaded > 0 && Downloaded == range.Length.Value)', state)
        self.assertIn('Downloaded > 0 && TotalBytes.HasValue && Downloaded == TotalBytes.Value', state)
        self.assertNotIn('downloaded >= totalBytes', service)
        self.assertIn('HTTP 200 ignores Range: never append', state)

    def test_retries_preserve_failure_and_external_cancellation(self):
        service = read(SERVICE)
        self.assertIn('MaxDownloadRetries = 3', service)
        self.assertIn('MaxRangeSegments = 4096', service)
        self.assertIn('if (++rangeSegments >= MaxRangeSegments)', service)
        self.assertIn('while (attempt < MaxDownloadRetries)', service)
        self.assertIn('if (attempt + 1 >= MaxDownloadRetries)', service)
        self.assertIn('throw new IOException($"WinDbg download failed after {MaxDownloadRetries} attempts:', service)
        self.assertIn('catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)', service)
        self.assertIn('catch (InvalidOperationException)', service)
        self.assertIn('WinDbg download timed out ({watchdog.CancelReason})', service)
        self.assertNotIn('catch (Exception) when (attempt + 1 < MaxDownloadRetries)', service)

    def test_identity_encoding_and_validators_protect_byte_offsets(self):
        service = read(SERVICE)
        state = read(STATE)
        self.assertIn('AutomaticDecompression = DecompressionMethods.None', service)
        self.assertIn('AcceptEncoding.ParseAdd("identity")', service)
        self.assertIn('!string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)', state)
        self.assertIn('new GZipStream(content, CompressionMode.Decompress', service)
        self.assertIn('new DeflateStream(content, CompressionMode.Decompress', service)
        self.assertIn('if (etag is { IsWeak: false })', service)
        self.assertIn('request.Headers.IfRange = new RangeConditionHeaderValue(etag)', service)
        self.assertIn('request.Headers.IfRange = new RangeConditionHeaderValue(lastModified.Value)', service)
        self.assertIn('ETag.ToString(), currentEtag.ToString()', state)
        self.assertIn('LastModified.Value != currentModified.Value', state)

    def test_unsatisfied_range_rechecks_representation_before_completion(self):
        state = read(STATE)
        harness = read(HARNESS.parent / 'Program.cs')
        self.assertIn('return PrepareUnsatisfiedRange(response)', state)
        self.assertIn('private ResponseAction PrepareUnsatisfiedRange(HttpResponseMessage response)', state)
        method = state.split('private ResponseAction PrepareUnsatisfiedRange', 1)[1].split('private void CaptureValidators', 1)[0]
        self.assertIn('if (Downloaded > 0 && ValidatorsConflict(response))', method)
        self.assertIn('Restart("WinDbg package changed before the download could complete.")', method)
        self.assertLess(method.index('ValidatorsConflict'), method.index('return ResponseAction.Complete'))
        self.assertIn('Unsatisfied(4, "\\"new\\"")', harness)
        self.assertIn('Unsatisfied(null, null, oldDate.AddDays(1))', harness)

    def test_trusted_manifest_redirects_and_signature_are_unchanged(self):
        service = read(SERVICE)
        self.assertIn('https://aka.ms/windbg/download', service)
        self.assertIn('AllowAutoRedirect = false', service)
        self.assertIn('if (!IsTrustedMicrosoftDownloadUri(current))', service)
        self.assertIn('Blocked redirect to untrusted host', service)
        self.assertIn('MainBundle', service)
        self.assertIn('MainPackage', service)
        self.assertIn('if (bundleUri is null || !IsTrustedMicrosoftDownloadUri(bundleUri))', service)
        self.assertIn('VerifyAuthenticodeFile(tempBundlePath, out var signer)', service)
        self.assertIn('signer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)', service)
        self.assertLess(service.index('DownloadTrustedFileAsync(bundleUri'), service.index('VerifyAuthenticodeFile'))
        self.assertLess(service.index('VerifyAuthenticodeFile'), service.index('pm.AddPackageAsync'))

    def test_runtime_harness_when_dotnet9_is_available(self):
        dotnet = shutil.which('dotnet')
        if not dotnet:
            self.skipTest('.NET SDK unavailable; Python contracts still run')
        sdks = subprocess.run([dotnet, '--list-sdks'], cwd=ROOT, text=True, capture_output=True, check=True).stdout
        if not re.search(r'^9\.', sdks, re.MULTILINE):
            self.skipTest('.NET 9 SDK unavailable; Python contracts still run')
        result = subprocess.run([dotnet, 'run', '--project', str(HARNESS)], cwd=ROOT, text=True, capture_output=True, check=True)
        self.assertIn('PASS: WinDbg bundle download state', result.stdout)


if __name__ == '__main__':
    unittest.main()
