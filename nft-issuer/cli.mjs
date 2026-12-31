try {
  if (process.argv[2] === 'serve') await import('./server.mjs');
  else {
    if (!['address', 'status'].includes(process.argv[2])) throw Error('Only address and status are available');
    const { execute } = await import('./issuer.mjs');
    const [action, id, num, slug] = process.argv.slice(2);
    console.log(JSON.stringify(await execute(action, id, num, null, null, null, null, null, slug)));
  }
} catch (error) {
  console.error(error instanceof SyntaxError ? 'Invalid JSON configuration' : error.message);
  process.exitCode = 1;
}
