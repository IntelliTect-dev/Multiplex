// Renews the TripIt session without a person: the local MCP server runs this when TripIt
// rejects the session. It reads the session from a capture browser that is already open. It
// never opens a browser and never brings a window to the front (#556); with none open it
// fails, and the person runs extract-session.js.

require('./extract-session').run({ quiet: true });
