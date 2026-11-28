const net = require("node:net");
const listen = net.Server.prototype.listen;

// Playground has no listen-host setting. Restrict its unspecified TCP binds.
net.Server.prototype.listen = function (...args) {
  if (typeof args[0] === "number" &&
      (args.length === 1 || typeof args[1] === "function")) {
    args.splice(1, 0, "127.0.0.1");
  }
  return Reflect.apply(listen, this, args);
};
