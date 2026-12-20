class MicTap extends AudioWorkletProcessor {
  constructor() {
    super();
    this.samples = [];
    this.target = 960;
  }

  process(inputs) {
    const channel = inputs[0] && inputs[0][0];
    if (!channel) return true;
    for (let i = 0; i < channel.length; i++) this.samples.push(channel[i]);
    while (this.samples.length >= this.target) {
      const frame = this.samples.splice(0, this.target);
      const pcm = new Int16Array(this.target);
      for (let i = 0; i < frame.length; i++) {
        const value = Math.max(-1, Math.min(1, frame[i]));
        pcm[i] = value < 0 ? value * 0x8000 : value * 0x7fff;
      }
      this.port.postMessage(pcm.buffer, [pcm.buffer]);
    }
    return true;
  }
}

registerProcessor("phonemic-mic", MicTap);
