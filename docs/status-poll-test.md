# OQC #142 status refresh test

Use a development headset already configured for `dev_offline`. The same test APK runs both modes. This test changes how frequently OQC prepares a status report. It keeps the USB check, native status timer, capture settings and recording controls running.

1. With OQC closed, leave `oqc_reduce_status.flag` absent from the app's persistent files directory for the baseline. Launch OQC. Check that logcat shows `Reduce status polls during recording = False`.
2. Select Recordings, keep both controllers visible and stationary and capture 180 seconds with Perfetto. Save the pose files, start and stop receipts and trace together.
3. After stopping and closing OQC, create an empty `oqc_reduce_status.flag` in the same directory. Restart and verify the log shows `True`. Repeat under the same conditions. Remove the test flag and restart to restore the baseline. Repeat in reverse order to check for warm-up effects.

In reduced mode an active episode skips the preliminary poll report if OQC offered a report from a USB result within the last 750 ms. A fresh USB result still triggers its own report. If no recent result exists the normal poll report runs. The flag has no effect outside development offline mode.

Check for `OQC.Rig.StatusPollSkipped` in reduced mode. Compare counts and durations of `OQC.Rig.StatusSnapshot`, `OQC.Rig.StatusAssemblyWorker` and `OQC.Rig.StatusParseWorker` per minute. Confirm that fewer reports were actually processed. If there were no skips or the workload did not fall, the comparison is inconclusive.

Within each rig window compare synchronized head and controller intervals under 5 ms per minute, intervals over 60 ms and the maximum interval. Report tracking loss separately. Repeat shortened takes. A reduction would implicate the extra status work. This test alone cannot distinguish parsing from assembly or explain the original field freeze.
