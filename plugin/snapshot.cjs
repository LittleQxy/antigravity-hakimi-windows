'use strict';

async function snapshot(argument) {
  if (argument === '--cli-status') return require('./cli-status.cjs').readCliStatus();
  const { readUsage, maxDays } = require('./data.cjs');
  const days = Number(argument);
  if (!Number.isInteger(days) || days < 1 || days > maxDays) throw new Error('统计范围应为 1 至 ' + maxDays + ' 天。');
  return readUsage({ days });
}

snapshot(process.argv[2]).then(
  result => process.stdout.write(JSON.stringify(result)),
  error => {
    process.stderr.write(String(error.message || error));
    process.exitCode = 1;
  }
);
