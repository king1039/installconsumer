module.exports = function configureServiceAccount(service, prefix) {
  const account = process.env[`${prefix}_ACCOUNT`];
  const password = process.env[`${prefix}_PASSWORD`];
  if (!account && !password) return;
  if (!account || !password) {
    throw new Error(`Set both ${prefix}_ACCOUNT and ${prefix}_PASSWORD, or neither.`);
  }
  service.logOnAs.account = account;
  service.logOnAs.password = password;
  service.logOnAs.domain = process.env[`${prefix}_DOMAIN`] || process.env.COMPUTERNAME;
};
