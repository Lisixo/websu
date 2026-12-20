/* @refresh reload */
import { render } from '@solidjs/web';
import './index.css';
import App from './App.tsx';
import { installLogCollector } from './runtime/log-collector.ts';

installLogCollector();

const root = document.getElementById('root');

render(() => <App />, root!);
