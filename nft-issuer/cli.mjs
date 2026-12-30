try {
  if (process.argv[2] === 'serve') await import('./server.mjs');
  else {
    const { execute } = await import('./issuer.mjs');
    console.log(JSON.stringify(await execute(...process.argv.slice(2))));
  }
} catch (error) {
  console.error(error instanceof SyntaxError ? 'Invalid JSON configuration' : error.message);
  process.exitCode = 1;
}
