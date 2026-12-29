#!/usr/bin/env python3
#--------------------------------------------------------------------------------------------------------------------#
#! @file mcpc.py
#
#! @brief Smoke-test MCP client for a TiaMcpServer running with --tcp on a remote host, reached via ssh -W.
#
#! @section DESCRIPTION
#! Opens an ssh -W tunnel to the server's loopback port, initialises an MCP session (advertising elicitation), then
#! runs a list of tool calls and prints each result. Remember that every new connection must call Connect first.
#! Elicitations are answered automatically only for block imports ("Yes, import"); anything else, a download in
#! particular, is DECLINED, so this client can never stop or download a CPU. Use a real MCP client for that.
#!
#! Example:
#!   mcpc.py --host tia-host --user me --key ~/.ssh/id_tia \
#!       '[["Connect",{}],["GetProjects",{}]]'
#
#! @copyright     MIT License, see LICENSE.txt
#--------------------------------------------------------------------------------------------------------------------#
import argparse
import json
import subprocess
import time


#--------------------------------------------------------------------------------------------------------------------#
# Class: McpClient
#
# One MCP session over the stdin/stdout of an ssh -W process. Not thread safe.
class McpClient:
    def __init__(self, host, user, key, port):
        cmd = ["ssh", "-W", f"127.0.0.1:{port}", "-o", "LogLevel=ERROR", "-o", "BatchMode=yes"]
        if key:
            cmd += ["-i", key]
        cmd.append(f"{user}@{host}")
        self._proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, bufsize=1)
        self._next_id = 0

    def _send(self, msg):
        self._proc.stdin.write(json.dumps(msg) + "\n")
        self._proc.stdin.flush()

    #----------------------------------------------------------------------------------------------------------------#
    #! Answer a server-initiated request. Only an import confirmation is accepted; everything else is declined.
    #! @param[in]  req - the JSON-RPC request from the server
    #
    def _answer(self, req):
        print("<< server request:", json.dumps(req)[:600])
        result = {}
        if req["method"] == "elicitation/create":
            props = req["params"].get("requestedSchema", {}).get("properties", {})
            content = {}
            for name, schema in props.items():
                if schema.get("type") == "boolean":
                    content[name] = True
                elif schema.get("type") == "array":
                    content[name] = [schema["items"]["enum"][0]]
                else:
                    content[name] = schema.get("default", "")
            if content.get("confirmation") == ["Yes, import"]:
                print(">> elicitation accepted:", content)
                result = {"action": "accept", "content": content}
            else:
                print(">> elicitation DECLINED (only imports are auto-confirmed):", content)
                result = {"action": "decline"}
        self._send({"jsonrpc": "2.0", "id": req["id"], "result": result})

    #----------------------------------------------------------------------------------------------------------------#
    #! Send a request (or notification) and wait for its response, answering server requests meanwhile.
    #! @param[in]  method - JSON-RPC method
    #! @param[in]  params - parameters, or None
    #! @param[in]  notify - True for a notification (no response expected)
    #! @retval     dict - the response, or None for a notification
    #
    def rpc(self, method, params=None, notify=False):
        msg = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            msg["params"] = params
        if not notify:
            self._next_id += 1
            msg["id"] = self._next_id
        self._send(msg)
        if notify:
            return None
        while True:
            line = self._proc.stdout.readline()
            if not line:
                raise SystemExit("server closed the connection")
            resp = json.loads(line)
            if "method" in resp and "id" in resp:
                self._answer(resp)
            elif resp.get("id") == self._next_id:
                return resp
            else:
                print("<<", line[:400].rstrip())

    def close(self):
        self._proc.stdin.close()
        self._proc.terminate()


#--------------------------------------------------------------------------------------------------------------------#
#! Print one tool result: its text content, truncated, with timing and the isError flag.
#! @param[in]  tool    - tool name
#! @param[in]  resp    - JSON-RPC response
#! @param[in]  elapsed - seconds the call took
#
def _print_result(tool, resp, elapsed):
    res = resp.get("result") or resp.get("error")
    if isinstance(res, dict) and "content" in res:
        text = "".join(c.get("text", "") for c in res["content"])
    else:
        text = json.dumps(res)
    is_error = res.get("isError") if isinstance(res, dict) else "?"
    print(f"--- {tool} ({elapsed:.1f}s) isError={is_error}\n{text[:3000]}")


def main():
    ap = argparse.ArgumentParser(description="Run MCP tool calls against a remote TiaMcpServer --tcp.")
    ap.add_argument("--host", required=True, help="TIA Portal host (ssh)")
    ap.add_argument("--user", required=True, help="ssh user")
    ap.add_argument("--key", help="ssh identity file")
    ap.add_argument("--port", type=int, default=8765, help="server port on the host's loopback (default 8765)")
    ap.add_argument("calls", help='JSON list of [tool, args], e.g. \'[["Connect",{}]]\'; "tools/list" lists tools')
    args = ap.parse_args()

    client = McpClient(args.host, args.user, args.key, args.port)
    start = time.time()
    resp = client.rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {"elicitation": {}},
                                     "clientInfo": {"name": "mcpc", "version": "1"}})
    print("init:", resp["result"]["serverInfo"], f"{time.time() - start:.1f}s")
    client.rpc("notifications/initialized", notify=True)
    for tool, tool_args in json.loads(args.calls):
        start = time.time()
        if tool == "tools/list":
            resp = client.rpc("tools/list", {})
            print("tools:", len(resp["result"]["tools"]))
            continue
        resp = client.rpc("tools/call", {"name": tool, "arguments": tool_args})
        _print_result(tool, resp, time.time() - start)
    client.close()


if __name__ == "__main__":
    main()
